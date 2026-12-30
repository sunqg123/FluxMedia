using System.Diagnostics;

namespace FluxMedia.Playback.Internal;

/// <summary>
/// 合并跳转请求，并独立维护执行与自适应策略。
/// </summary>
internal sealed class PlaybackSeekController : IAsyncDisposable
{
    /// <summary>
    /// 跳转合并延迟。
    /// </summary>
    private static readonly TimeSpan SeekCoalesceDelay = TimeSpan.FromMilliseconds(33);

    /// <summary>
    /// 最小跳转合并延迟。
    /// </summary>
    private static readonly TimeSpan MinSeekCoalesceDelay = TimeSpan.FromMilliseconds(16);

    /// <summary>
    /// 最大跳转合并延迟。
    /// </summary>
    private static readonly TimeSpan MaxSeekCoalesceDelay = TimeSpan.FromMilliseconds(66);

    /// <summary>
    /// 慢速解复用跳转阈值。
    /// </summary>
    private static readonly TimeSpan SlowDemuxSeekThreshold = TimeSpan.FromMilliseconds(350);

    /// <summary>
    /// 慢速首次界面跳转阈值。
    /// </summary>
    private static readonly TimeSpan SlowFirstUiSeekThreshold = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// 当前跳转合并等待时间（时钟刻度）。
    /// </summary>
    private long _adaptiveSeekCoalesceDelayTicks = SeekCoalesceDelay.Ticks;

    /// <summary>
    /// 保护待执行请求及处理任务。
    /// </summary>
    private readonly object _sync = new();
    private readonly SemaphoreSlim _dispatch = new(1, 1);

    // 相对步进必须等已提交的定位落地，再读取画面位置。取消尚未提交的旧拖动，保留之后到来的新请求。
    public async ValueTask<PlaybackResult> RunExactAsync(Func<ValueTask<PlaybackResult>> command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CancelPending();
        await _dispatch.WaitAsync(token).ConfigureAwait(false);
        try { return await command().ConfigureAwait(false); }
        finally { _dispatch.Release(); }
    }

    private readonly Func<List<SeekRequest>, CancellationToken, Task<PlaybackResult>> _execute;
    private List<SeekRequest>? _pending;
    private List<SeekRequest>? _waitingForGate;
    private CancellationToken _lifetime;
    private Task? _processing;
    /// <summary>
    /// 请求递增标识。
    /// </summary>
    private long _nextId;
    /// <summary>
    /// 是否已经释放。
    /// </summary>
    private bool _disposed;
    /// <summary>
    /// 当前执行与合并策略所需的状态。
    /// </summary>
    private volatile PlaybackSeekState _operation = new();

    public PlaybackSeekFrame? Active => _operation is { TotalElapsed: null } active ? active.Request : null;

    /// <summary>
    /// 已发布的不可变请求快照。
    /// </summary>
    public PlaybackSeekState Operation => _operation;

    /// <summary>
    /// 下一次合并等待时间。
    /// </summary>
    public TimeSpan CoalesceDelay => GetAdaptiveSeekCoalesceDelay();

    /// <summary>
    /// 绑定实际跳转动作。
    /// </summary>
    public PlaybackSeekController(Func<List<SeekRequest>, CancellationToken, Task<PlaybackResult>> execute)
        => _execute = execute;

    public async Task<PlaybackResult> Enqueue(TimeSpan target, CancellationToken lifetime, CancellationToken caller)
    {
        lifetime.ThrowIfCancellationRequested();
        var request = new SeekRequest(target, caller);
        using var registration = caller.Register(request.Cancel);
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PlaybackSeekController));
            lifetime.ThrowIfCancellationRequested();
            _lifetime = lifetime;
            (_pending ??= new()).Add(request);
            _processing ??= Task.Run(ProcessAsync);
        }
        return await request.Completion.Task.ConfigureAwait(false);
    }

    private async Task ProcessAsync()
    {
        long? started = null;
        while (true)
        {
            var delay = CoalesceDelay - (started.HasValue ? PlaybackClock.ElapsedSince(started.Value) : TimeSpan.Zero);
            if (delay > TimeSpan.Zero) await Task.Delay(delay).ConfigureAwait(false);
            List<SeekRequest> batch;
            CancellationToken token;
            lock (_sync)
            {
                if (_pending is null)
                {
                    _processing = null;
                    return;
                }
                batch = _waitingForGate = _pending;
                _pending = null;
                token = _lifetime;
            }
            try
            {
                token.ThrowIfCancellationRequested();
                if (batch.TrueForAll(item => item.Completion.Task.IsCompleted)) continue;
                started = Stopwatch.GetTimestamp();
                await _dispatch.WaitAsync(token).ConfigureAwait(false);
                PlaybackResult result;
                try { result = await _execute(batch, token).ConfigureAwait(false); }
                finally { _dispatch.Release(); }
                foreach (var item in batch) item.Completion.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                foreach (var item in batch) item.Completion.TrySetCanceled();
            }
            catch (Exception error)
            {
                foreach (var item in batch) item.Completion.TrySetException(error);
            }
            finally { lock (_sync) _waitingForGate = null; }
        }
    }

    // 与取消互斥。最后一个仍有效的目标生效，已经取消的请求不会覆盖前面的有效请求。
    public PlaybackSeekFrame Begin(List<SeekRequest>? batch, TimeSpan exactTarget)
    {
        lock (_sync)
        {
            var target = exactTarget;
            var count = 0;
            if (batch is not null)
            {
                foreach (var item in batch)
                    if (item.TryCommit()) { target = item.Target; count++; }
                if (count == 0) throw new OperationCanceledException();
            }
            var seek = new PlaybackSeekFrame(++_nextId, target, batch is null);
            _operation = new PlaybackSeekState
            {
                Request = seek,
                CoalescedRequestCount = batch is null ? 1 : count
            };
            return seek;
        }
    }

    public void CancelPending()
    {
        lock (_sync)
        {
            if (_pending is not null)
                foreach (var request in _pending) request.Cancel();
            if (_waitingForGate is not null)
                foreach (var request in _waitingForGate) request.Cancel();
            _pending = null;
        }
    }

    /// <summary>
    /// 只用帧率设置初值，实际拖动后继续按响应耗时自适应。
    /// </summary>
    public void SetFrameRate(double? fps)
    {
        if (!(fps > 0) || double.IsInfinity(fps.Value)) return;
        var initial = Math.Clamp(1000 / fps.Value, MinSeekCoalesceDelay.TotalMilliseconds, MaxSeekCoalesceDelay.TotalMilliseconds);
        Interlocked.Exchange(ref _adaptiveSeekCoalesceDelayTicks, TimeSpan.FromMilliseconds(initial).Ticks);
    }

    public void Reset()
    {
        lock (_sync)
        {
            CancelPending();
            _operation = new PlaybackSeekState();
            Interlocked.Exchange(ref _adaptiveSeekCoalesceDelayTicks, SeekCoalesceDelay.Ticks);
        }
    }
    /// <summary>
    /// 等待调度线程退出，不再接受请求。
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task? processing;
        lock (_sync)
        {
            _disposed = true;
            CancelPending();
            processing = _processing;
        }
        if (processing is not null)
            await processing.ConfigureAwait(false);
    }

    /// <summary>
    /// 保存实际执行路径和自适应策略需要的定位耗时。
    /// </summary>
    public void SetPath(PlaybackSeekPath path, TimeSpan? elapsed)
    {
        lock (_sync)
            _operation = _operation with
            {
                Path = path,
                DemuxerSeekElapsed = elapsed
            };
    }

    // 等待核心首帧，不等待应用事件或 UI 提交。只有预滚仍在推进才延长观察。
    public async Task<bool> WaitForFirstFrameAsync(Task? pipeline, CancellationToken token)
    {
        var request = Active;
        if (pipeline is null || request is null) return false;
        var receipt = await request.WaitAsync(pipeline, token).ConfigureAwait(false);
        if (receipt is null) return false;
        RecordFirstFrame(request.RequestId, receipt.Value);
        return true;
    }

    /// <summary>
    /// 只接收当前请求的首帧，避免覆盖后续请求。
    /// </summary>
    private void RecordFirstFrame(long requestId, SeekFrameReceipt receipt)
    {
        lock (_sync)
            if (_operation.Request?.RequestId == requestId)
                _operation = _operation with
                {
                    Receipt = receipt
                };
    }

    /// <summary>
    /// 记录首帧恢复，供后续合并策略退避。
    /// </summary>
    public void MarkRecoveryAttempted()
    {
        lock (_sync)
            _operation = _operation with
            {
                RecoveryAttempted = true
            };
    }

    /// <summary>
    /// 使用本次执行耗时更新下一次合并间隔。
    /// </summary>
    public void Complete(PlaybackSeekFrame seek)
    {
        lock (_sync)
        {
            _operation = _operation with
            {
                TotalElapsed = seek.Elapsed
            };
            seek.ReleaseEpoch();
            if (!seek.Exact) UpdateStrategy(_operation);
        }
    }

    /// <summary>
    /// 读取当前自适应跳转合并间隔。
    /// </summary>
    private TimeSpan GetAdaptiveSeekCoalesceDelay()
    {
        return TimeSpan.FromTicks(Interlocked.Read(ref _adaptiveSeekCoalesceDelayTicks));
    }

    /// <summary>
    /// 根据跳转耗时调整后续合并策略。
    /// </summary>
    private void UpdateStrategy(PlaybackSeekState seek)
    {
        var next = GetAdaptiveSeekCoalesceDelay();
        var slowDemux = seek.DemuxerSeekElapsed >= SlowDemuxSeekThreshold;
        var slowFirstUi = seek.FirstFrameElapsed >= SlowFirstUiSeekThreshold;
        var heavyDrag = seek.CoalescedRequestCount >= 4;
        var fullRestart = seek.Path == PlaybackSeekPath.FullRestart;
        var recovered = seek.RecoveryAttempted;

        if (heavyDrag)
        {
            next = MinSeekCoalesceDelay;
        }
        else if (slowDemux || slowFirstUi || fullRestart || recovered)
        {
            next = TimeSpan.FromMilliseconds(Math.Min(MaxSeekCoalesceDelay.TotalMilliseconds, next.TotalMilliseconds + 20));
        }
        else if (seek.Path == PlaybackSeekPath.Demuxer && seek.CoalescedRequestCount <= 1 && seek.TotalElapsed <= TimeSpan.FromMilliseconds(180))
        {
            next = TimeSpan.FromMilliseconds(Math.Max(MinSeekCoalesceDelay.TotalMilliseconds, next.TotalMilliseconds - 10));
        }

        Interlocked.Exchange(ref _adaptiveSeekCoalesceDelayTicks, next.Ticks);
    }

}
