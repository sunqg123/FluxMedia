using System.Diagnostics;
using FluxMedia.Core.Models;

namespace FluxMedia.Playback.Internal;

/// <summary>
/// 一次跳转独立等待本代有效首帧。
/// </summary>
internal sealed class PlaybackSeekFrame
{
    /// <summary>
    /// 保护绑定代次与首帧通知一起切换。
    /// </summary>
    private readonly object _sync = new();
    /// <summary>
    /// 本次原生定位完成后允许接收的代次。
    /// </summary>
    private VideoFrameEpoch? _epoch;
    /// <summary>
    /// 本代首帧的完成通知。
    /// </summary>
    private TaskCompletionSource<SeekFrameReceipt>? _completion;

    /// <summary>
    /// 固定请求和开始时间。
    /// </summary>
    public PlaybackSeekFrame(long requestId, TimeSpan target, bool exact)
    {
        RequestId = requestId;
        Target = target;
        StartedAt = DateTimeOffset.UtcNow;
        Exact = exact;
    }

    private readonly long _started = Stopwatch.GetTimestamp();
    public TimeSpan Elapsed => PlaybackClock.ElapsedSince(_started);
    public TimeSpan Target { get; }
    public bool Exact { get; }

    /// <summary>
    /// 所属跳转编号。
    /// </summary>
    public long RequestId
    {
        get;
    }
    /// <summary>
    /// 本次执行开始时间。
    /// </summary>
    public DateTimeOffset StartedAt
    {
        get;
    }
    /// <summary>
    /// 跳转首帧等待上限。
    /// </summary>
    private static readonly TimeSpan SeekFirstFrameTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// 预滚持续推进时最多等待的首帧观察周期数。
    /// </summary>
    private const int SeekFirstFrameWaitIntervals = 4;

    public async Task<SeekFrameReceipt?> WaitAsync(Task pipeline, CancellationToken token)
    {
        Task<SeekFrameReceipt> first;
        VideoFrameEpoch epoch;
        lock (_sync)
        {
            if (_completion is null || _epoch is null) return null;
            first = _completion.Task;
            epoch = _epoch;
        }

        var progress = epoch.PrerollFrames;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            for (var interval = 0; interval < SeekFirstFrameWaitIntervals; interval++)
            {
                var deadline = Task.Delay(SeekFirstFrameTimeout, wait.Token);
                var finished = await Task.WhenAny(first, deadline, pipeline).ConfigureAwait(false);
                if (first.IsCompleted) return await first.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var current = epoch.PrerollFrames;
                if (finished == pipeline || !epoch.IsCurrent || current == progress) break;
                progress = current;
            }
            return null;
        }
        finally { wait.Cancel(); }
    }

    /// <summary>
    /// 定位或重建完成后绑定独立帧代次。
    /// </summary>
    public void BindEpoch(VideoFrameEpoch epoch)
    {
        lock (_sync)
        {
            _epoch = epoch;
            _completion = new TaskCompletionSource<SeekFrameReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void ReleaseEpoch()
    {
        lock (_sync)
        {
            _epoch = null;
            _completion = null;
        }
    }

    /// <summary>
    /// 选帧由解码器统一完成。仅接收本次定位的有效首帧，旧帧不会结束等待。
    /// </summary>
    public bool TryAccept(VideoFrame frame)
    {
        lock (_sync)
        {
            if (_completion is null || _completion.Task.IsCompleted || _epoch is null || !frame.IsCurrent || !frame.IsFromEpoch(_epoch))
                return false;
            return _completion.TrySetResult(new SeekFrameReceipt(frame.Timestamp, Elapsed, frame.TimelineId, frame.Sequence));
        }
    }
}

internal readonly record struct SeekFrameReceipt(TimeSpan Timestamp, TimeSpan Elapsed, long TimelineId, long Sequence);
