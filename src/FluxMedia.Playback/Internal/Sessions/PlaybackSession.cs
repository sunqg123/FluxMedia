using FluxMedia.Core.Errors;
using FluxMedia.Core.Models;
using FluxMedia.Core.State;
using FluxMedia.Playback.Internal;
using FluxMedia.Playback.Internal.Audio;

namespace FluxMedia.Playback;

/// <summary>
/// 管理媒体打开、播放控制和音视频输出。
/// </summary>
internal sealed partial class PlaybackSession : AsyncMediaStateMachine<PlaybackState>
{
    /// <summary>
    /// 创建会话时保存的默认配置。
    /// </summary>
    private readonly PlaybackOptions _defaultOptions;

    /// <summary>
    /// 引擎启动时校验通过的共享策略。
    /// </summary>
    private readonly FluxEngineOptions _engineOptions;

    /// <summary>
    /// 传给音视频解码线程的同步信号。
    /// </summary>
    private readonly PlaybackTransport _transport = new();
    private readonly PlaybackAudioLifetime _audioLifetime;

    public override PlaybackState State => _transport.Current.State;

    protected override void CommitState(PlaybackState state)
    {
        if (state is PlaybackState.Ready or PlaybackState.Playing or PlaybackState.Seeking)
            _videoFrames.BeginOutput();
        else if (state is PlaybackState.Completed or PlaybackState.Failed or PlaybackState.Stopping or PlaybackState.Disposed)
            _videoFrames.ResetPublicOutput(drainLast: state == PlaybackState.Completed);
        _transport.Transition(state, _seeking.Active?.Exact == false && _transport.Current.PlayIntent);
        UpdateProgressSubscription();
        Demuxer?.NotifyControlChanged();
        _rates.Wake();
    }

    /// <summary>
    /// 串行执行播放管线变更的锁。
    /// </summary>
    private readonly SemaphoreSlim _pipelineMutationGate = new(1, 1);

    /// <summary>
    /// 取消跳转和管线恢复操作的信号源。
    /// </summary>
    private CancellationTokenSource? _operationCts;

    /// <summary>
    /// 停止请求版本，防止等待锁的动作复活旧操作。
    /// </summary>
    private int _cancelVersion;

    /// <summary>
    /// 安全读取当前操作令牌，已退役的操作按取消处理。
    /// </summary>
    private CancellationToken OperationToken
    {
        get
        {
            var source = _operationCts;
            if (source is null)
                return new CancellationToken(true);
            try
            {
                return source.Token;
            }
            catch (ObjectDisposedException) { return new CancellationToken(true); }
        }
    }

    /// <summary>
    /// 当前打开媒体实际使用的配置。
    /// </summary>
    private PlaybackOptions _currentOptions;

    private bool WorkersPaused() => _transport.Current.HoldVideo;

    // 同一媒体的硬件解码失败后，后续重建也沿用软件路径。
    private bool _forceSoftware;

    /// <summary>
    /// 当前媒体的换速请求与唯一实际速度来源。
    /// </summary>
    private readonly PlaybackRateController _rates;

    /// <summary>
    /// 当前音量，范围为 0 到 1。
    /// </summary>
    private double _volume;

    /// <summary>
    /// 是否处于静音状态。
    /// </summary>
    private bool _isMuted;

    /// <summary>
    /// 初始化播放会话所需的状态和资源。
    /// </summary>
    public PlaybackSession(FluxEngineOptions engineOptions, PlaybackOptions? defaultOptions = null,
        Func<Guid, IAudioOutputDevice>? createOutput = null) : base(nameof(PlaybackSession))
    {
        _audioLifetime = new PlaybackAudioLifetime(createOutput);
        _engineOptions = engineOptions;
        _defaultOptions = defaultOptions ?? new PlaybackOptions();
        NetworkPlaybackOptions.Validate(_defaultOptions.Network);
        if (!IsFiniteVolume(_defaultOptions.InitialVolume))
            throw new ArgumentOutOfRangeException(nameof(PlaybackOptions.InitialVolume), _defaultOptions.InitialVolume,
                "初始音量必须为有限值，不能为 NaN 或无穷值。");
        _currentOptions = _defaultOptions;
        _rates = new PlaybackRateController(_engineOptions, InstanceId, WorkersPaused);
        _rates.Changed += OnPlaybackRateChanged;
        _rates.CommitFaulted += OnRateCommitFaulted;
        _rates.Reset(_defaultOptions);
        _volume = Math.Clamp(_defaultOptions.InitialVolume, 0, 1);
        _isMuted = _defaultOptions.InitialMuted;
        _videoFrames = new PlaybackVideoFrameHub();
        _positionNotifications = new PlaybackPositionNotificationGate(
            () => State == PlaybackState.Playing && !IsDisposed && HasProgressSubscribers(), RequestProgress);
        _seeking = new PlaybackSeekController(ExecuteQueuedSeekAsync);
    }

    /// <summary>
    /// 检查播放状态是否允许切换。
    /// </summary>
    protected override bool IsTransitionAllowed(PlaybackState previousState, PlaybackState nextState)
    {
        if (nextState == PlaybackState.Disposed)
        {
            return previousState != PlaybackState.Disposed;
        }
        if (nextState == PlaybackState.Stopping)
        {
            return previousState is not PlaybackState.Created and not PlaybackState.Disposed;
        }

        return previousState switch
        {
            PlaybackState.Created => nextState == PlaybackState.Opening,
            PlaybackState.Opening => nextState is PlaybackState.Ready or PlaybackState.Failed,
            PlaybackState.Ready => nextState is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Seeking or PlaybackState.Failed,
            PlaybackState.Playing => nextState is PlaybackState.Paused or PlaybackState.Seeking or PlaybackState.Completed or PlaybackState.Failed,
            PlaybackState.Paused => nextState is PlaybackState.Playing or PlaybackState.Seeking or PlaybackState.Completed or PlaybackState.Failed,
            PlaybackState.Seeking => nextState is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Completed or PlaybackState.Failed,
            PlaybackState.Stopping => nextState is PlaybackState.Stopped or PlaybackState.Failed,
            PlaybackState.Stopped => nextState is PlaybackState.Opening or PlaybackState.Playing or PlaybackState.Failed,
            PlaybackState.Completed => nextState is PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Seeking or PlaybackState.Failed,
            PlaybackState.Failed => nextState == PlaybackState.Opening,
            PlaybackState.Disposed => false,
            _ => false
        };
    }

    /// <summary>
    /// 当前已打开的本地文件或网络媒体源。
    /// </summary>
    public MediaSource? CurrentSource
    {
        get; private set;
    }

    /// <summary>
    /// 当前媒体的容器和音视频流信息。
    /// </summary>
    public MediaInfo? CurrentMediaInfo
    {
        get; private set;
    }

    /// <summary>
    /// 当前处理到的媒体时间。
    /// </summary>
    public TimeSpan CurrentTime => _transport.Position(Duration);

    /// <summary>
    /// 媒体总时长，未知时为空。
    /// </summary>
    public TimeSpan? Duration => CurrentMediaInfo?.Duration > TimeSpan.Zero ? CurrentMediaInfo.Duration : null;

    /// <summary>
    /// 网络源没有有限总时长时按直播处理。
    /// </summary>
    public bool IsLive
    {
        get
        {
            var source = CurrentSource;
            var info = CurrentMediaInfo;
            return source is not null && info is not null && PlaybackTimingPolicy.IsLiveNetworkSource(source, info.Duration);
        }
    }

    /// <summary>
    /// 由核心统一提供的跳转权限，跳转过程中仍可提交新目标。
    /// </summary>
    public bool CanSeek => !IsDisposed && State is (PlaybackState.Ready or PlaybackState.Playing or PlaybackState.Paused or PlaybackState.Seeking or PlaybackState.Completed)
        && !OperationToken.IsCancellationRequested && CanSeekCurrentSource();

    /// <summary>
    /// 播放速度。
    /// </summary>
    public double PlaybackRate => _rates.Snapshot.AppliedRate;

    /// <summary>
    /// 已确认的点播媒体允许倍速。
    /// </summary>
    public bool CanChangeSpeed => CanSeek;

    /// <summary>
    /// 音量。
    /// </summary>
    public double Volume => _volume;

    /// <summary>
    /// 是否静音。
    /// </summary>
    public bool IsMuted => _isMuted;

    /// <summary>
    /// 打开新媒体，取消旧操作后串行替换整条管线。
    /// </summary>
    public async ValueTask OpenAsync(PlaybackOpenRequest request, CancellationToken cancellationToken = default)
    {
        var cancelVersion = Volatile.Read(ref _cancelVersion);
        ThrowIfDisposed();
        if (!MediaSourcePolicy.TryValidate(request?.Source, out var source, out var validationError))
        {
            var error = CreateError(PlaybackError.OpenFailed, validationError) with
            {
                MediaSource = request?.Source?.Uri
            };
            NotifyFault(error);
            throw new PlaybackException(PlaybackError.OpenFailed, error);
        }
        cancellationToken.ThrowIfCancellationRequested();
        NetworkPlaybackOptions.Validate((request!.Options ?? _defaultOptions).Network);
        PlaybackRateController.ValidateOptions(request.Options ?? _defaultOptions);
        _operationCts?.Cancel();
        _rates.Retire(preservePending: false);
        await _pipelineMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stopResult = await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
            ThrowIfRecordingStopFailed(stopResult);
            ResetOperationLifetime();
            if (cancelVersion != Volatile.Read(ref _cancelVersion))
                _operationCts!.Cancel();
            await TransitionAsync(PlaybackState.Opening, cancellationToken).ConfigureAwait(false);
            _frameIndex = null;
            CurrentSource = source;
            CurrentMediaInfo = null;
            _currentOptions = request!.Options ?? _defaultOptions;
            _rates.Reset(_currentOptions);
            _positionNotifications.Reset();
            _forceSoftware = false;
            _seeking.Reset();
            _transport.Begin(TimeSpan.Zero, false);
            _recording.Reset();
            _videoFrames.ResetPublicOutput();
            try
            {
                var timeout = source.Kind == MediaSourceKind.NetworkStream ? _currentOptions.Network.OpenTimeout : _currentOptions.OpenTimeout;
                using var open = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _operationCts!.Token);
                open.CancelAfter(timeout);
                var pipeline = CreatePipeline(TimeSpan.Zero);
                await pipeline.PrepareAsync(open.Token).ConfigureAwait(false);
                CurrentMediaInfo = pipeline.Demuxer.MediaInfo ?? throw new InvalidOperationException("未读取到媒体信息。");
                _seeking.SetFrameRate(CurrentMediaInfo.VideoFrameRate);
                if (!CurrentMediaInfo.HasVideo)
                    throw new InvalidOperationException("当前媒体没有视频流。");
                ConfigureInitialRate();
                await TransitionAsync(PlaybackState.Ready, cancellationToken).ConfigureAwait(false);
                FluxEngine.Logger.Info(ComponentName,
                    $"SessionId={InstanceId} Event=MediaOpened SourceKind={source.Kind} IsLive={IsLive} Duration={Duration}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _operationCts?.IsCancellationRequested != false)
            {
                await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch (Exception exception)
            {
                var cleanup = await RetirePipelineAsync().ConfigureAwait(false);
                var failure = cleanup is null ? exception : new AggregateException("打开媒体失败，管线清理也发生错误。", exception, cleanup);
                _rates.Retire(preservePending: false);
                await TransitionAsync(PlaybackState.Failed).ConfigureAwait(false);
                var error = CreateError(PlaybackError.OpenFailed, exception is OperationCanceledException ? "打开媒体超时。" : $"打开媒体失败：{exception.Message}");
                NotifyFault(error, failure);
                throw new PlaybackException(PlaybackError.OpenFailed, error, failure);
            }
        }
        finally { _pipelineMutationGate.Release(); }
    }

    /// <summary>
    /// 启动解码和音频输出，结束后可重新播放。
    /// </summary>
    public async ValueTask<PlaybackResult> PlayAsync(CancellationToken cancellationToken = default)
    {
        var cancelVersion = Volatile.Read(ref _cancelVersion);
        await _pipelineMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (cancelVersion != Volatile.Read(ref _cancelVersion))
                throw new OperationCanceledException();
            return await PlayCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _pipelineMutationGate.Release(); }
    }

    /// <summary>
    /// 在管线锁内启动、重播或恢复，所有重建使用同一条路径。
    /// </summary>
    private async ValueTask<PlaybackResult> PlayCoreAsync(CancellationToken cancellationToken)
    {
        EnsureOpened();
        cancellationToken.ThrowIfCancellationRequested();
        if (State == PlaybackState.Failed)
            return ControlFailure(PlaybackError.InvalidState, "播放已失败，请重新打开媒体。");
        if (State == PlaybackState.Playing && _pipeline is { IsCanceled: false, Completion.IsCompleted: false })
            return PlaybackResult.Success();
        if (_operationCts is null || _operationCts.IsCancellationRequested)
            ResetOperationLifetime();
        if (State == PlaybackState.Paused && _pipeline is { IsCanceled: false, Completion.IsCompleted: false } livePipeline
            && livePipeline.Demuxer.IsLive)
        {
            livePipeline.Demuxer.ResetLivePreview();
            var sync = _transport.Begin(TimeSpan.Zero, true);
            _rates.Resync(sync.Version);
        }
        if (_transport.Current.PreviewOnly || _pipeline is null || _pipeline.IsCanceled || _pipeline.Completion?.IsCompleted == true)
        {
            var position = State is PlaybackState.Completed or PlaybackState.Stopped || IsAtDurationEnd(CurrentTime)
                ? TimeSpan.Zero : CurrentTime;
            var reason = State == PlaybackState.Paused && _transport.Current.PreviewOnly
                ? RestartReason.ResumePreview : RestartReason.Normal;
            await RestartPlaybackWorkerCoreAsync(position, true, cancellationToken, reason).ConfigureAwait(false);
        }
        else if (_pipeline.Completion is null)
        {
            await _recording.AttachAsync(_pipeline.Demuxer).ConfigureAwait(false);
            await TransitionAsync(PlaybackState.Playing, cancellationToken).ConfigureAwait(false);
            StartPipeline(_pipeline);
        }
        else
            await TransitionAsync(PlaybackState.Playing, cancellationToken).ConfigureAwait(false);
        return PlaybackResult.Success();
    }

    /// <summary>
    /// 暂停播放并保留当前位置。
    /// </summary>
    public async ValueTask<PlaybackResult> PauseAsync(CancellationToken cancellationToken = default)
    {
        var cancelVersion = Volatile.Read(ref _cancelVersion);
        var completion = _rates.Suspend(out _, defer: true);
        try
        {
            await WaitForRateBarrierAsync(completion, cancellationToken).ConfigureAwait(false);
            await _pipelineMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (cancelVersion != Volatile.Read(ref _cancelVersion))
                    throw new OperationCanceledException();
                if (State == PlaybackState.Failed)
                    return ControlFailure(PlaybackError.InvalidState, "播放已失败。");
                return await PauseCoreAsync(cancellationToken).ConfigureAwait(false);
            }
            finally { _pipelineMutationGate.Release(); }
        }
        finally { _rates.Resume(); }
    }

    /// <summary>
    /// 在管线锁内暂停，避免恢复过程覆盖用户意图。
    /// </summary>
    private async ValueTask<PlaybackResult> PauseCoreAsync(CancellationToken cancellationToken)
    {
        EnsureOpened();
        if (State is PlaybackState.Stopped or PlaybackState.Completed)
            return ControlFailure(PlaybackError.InvalidState, "播放已停止或结束，请先开始播放。");
        if (State == PlaybackState.Paused)
        {
            return PlaybackResult.Success();
        }

        cancellationToken.ThrowIfCancellationRequested();
        await TransitionAsync(PlaybackState.Paused, cancellationToken).ConfigureAwait(false);
        return PlaybackResult.Success();
    }

    /// <summary>
    /// 恢复暂停的播放。
    /// </summary>
    public ValueTask<PlaybackResult> ResumeAsync(CancellationToken cancellationToken = default)
    {
        return PlayAsync(cancellationToken);
    }

    /// <summary>
    /// 设置播放速度。
    /// </summary>
    public async ValueTask<PlaybackResult> SetPlaybackRateAsync(double rate, CancellationToken cancellationToken = default)
    {
        PlaybackRateRequest request;
        await _pipelineMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureOpened();
            cancellationToken.ThrowIfCancellationRequested();
            if (State is (PlaybackState.Playing or PlaybackState.Paused)
                && (OperationToken.IsCancellationRequested || _pipeline?.IsCanceled == true))
                return ControlFailure(PlaybackError.OperationCanceled, "播放操作正在结束。");
            request = _rates.Submit(rate, State != PlaybackState.Playing, CanChangeSpeed,
                IsLive ? "直播不支持倍速。" : "未知时长或当前媒体不支持倍速播放。");
        }
        finally { _pipelineMutationGate.Release(); }
        // 登记完成即释放管线锁；提交回调也不需要取得这把锁。
        return await _rates.WaitAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 设置音量，范围为 0 到 1。
    /// </summary>
    public ValueTask<PlaybackResult> SetVolumeAsync(double volume, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFiniteVolume(volume) || volume is < 0 or > 1)
        {
            var error = CreateError(PlaybackError.InvalidState, "音量必须为 0 到 1 之间的有限值。");
            NotifyFault(error);
            throw new PlaybackException(PlaybackError.InvalidState, error);
        }

        _volume = volume;
        _pipeline?.VolumeChanged();
        return new ValueTask<PlaybackResult>(PlaybackResult.Success());
    }

    /// <summary>
    /// 初始配置与运行时音量共用有限值检查。
    /// </summary>
    private static bool IsFiniteVolume(double volume) => !double.IsNaN(volume) && !double.IsInfinity(volume);

    /// <summary>
    /// 设置静音状态。
    /// </summary>
    public ValueTask<PlaybackResult> SetMutedAsync(bool muted, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _isMuted = muted;
        _pipeline?.VolumeChanged();
        return new ValueTask<PlaybackResult>(PlaybackResult.Success());
    }

    /// <summary>
    /// 获取已打开媒体的基本信息。
    /// </summary>
    public ValueTask<MediaInfo> GetMediaInfoAsync(CancellationToken cancellationToken = default)
    {
        EnsureOpened();
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<MediaInfo>(CurrentMediaInfo!);
    }

    /// <summary>
    /// 取消待执行操作并停止播放管线。
    /// </summary>
    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        var result = await StopPlaybackAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfRecordingStopFailed(result);
    }

    /// <summary>
    /// 取消操作并串行结束当前媒体。
    /// </summary>
    private async ValueTask<PlaybackResult> StopPlaybackAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CancelPendingOperations();
        await _pipelineMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _pipelineMutationGate.Release();
        }
    }

    /// <summary>
    /// 不等待命令锁，立即取消打开、跳转和重连。
    /// </summary>
    public void CancelPendingOperations()
    {
        Interlocked.Increment(ref _cancelVersion);
        try
        {
            _operationCts?.Cancel();
        }
        catch (ObjectDisposedException) { }
        _seeking.CancelPending();
        _rates.Retire(preservePending: false);
    }

    /// <summary>
    /// 释放管线并返回录制收尾结果。
    /// </summary>
    private async ValueTask<PlaybackResult> StopCoreAsync(CancellationToken cancellationToken)
    {
        if (_frameIndex is { } index)
        {
            _frameIndex = null;
            await index.ReleaseAsync().ConfigureAwait(false);
        }
        _rates.Retire(preservePending: false);
        if (IsDisposed || State == PlaybackState.Disposed)
            return PlaybackResult.Success();
        if (State is PlaybackState.Created or PlaybackState.Stopped)
        {
            var result = await StopRecordingCoreAsync(CancellationToken.None).ConfigureAwait(false);
            var stoppedCleanup = await RetirePipelineAsync().ConfigureAwait(false);
            if (stoppedCleanup is not null)
            {
                NotifyFault(CreateError(PlaybackError.PlayFailed, "停止播放时资源清理失败。"), stoppedCleanup);
                throw stoppedCleanup;
            }
            return result;
        }
        await TransitionAsync(PlaybackState.Stopping, cancellationToken).ConfigureAwait(false);
        _seeking.CancelPending();
        var recordingResult = await StopRecordingCoreAsync(CancellationToken.None).ConfigureAwait(false);
        var cleanupFailure = await RetirePipelineAsync().ConfigureAwait(false);
        try
        {
            _videoFrames.ResetPublicOutput();
        }
        catch (Exception exception)
        {
            cleanupFailure = cleanupFailure is null ? exception : new AggregateException("管线和视频输出清理均失败。", cleanupFailure, exception);
        }
        // 先收敛停止状态，再向调用方反馈清理错误。
        await TransitionAsync(PlaybackState.Stopped).ConfigureAwait(false);
        if (cleanupFailure is not null)
        {
            NotifyFault(CreateError(PlaybackError.PlayFailed, "停止播放时资源清理失败。"), cleanupFailure);
            throw cleanupFailure;
        }
        return recordingResult;
    }

    /// <summary>
    /// 停止唯一管线并释放会话级状态。
    /// </summary>
    protected override async ValueTask DisposeCoreAsync()
    {
        _positionNotifications.Dispose();
        var errors = new List<Exception>();
        try
        {
            await StopPlaybackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) { errors.Add(exception); }
        try
        {
            await _seeking.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) { errors.Add(exception); }
        try
        {
            _operationCts?.Dispose();
        }
        catch (Exception exception) { errors.Add(exception); }
        try
        {
            _videoFrames.ResetPublicOutput();
        }
        catch (Exception exception) { errors.Add(exception); }
        try
        {
            await TransitionAsync(PlaybackState.Disposed).ConfigureAwait(false);
        }
        catch (Exception exception) { errors.Add(exception); }

        if (errors.Count > 0)
            throw new AggregateException("播放会话资源释放失败。", errors);
    }

    /// <summary>
    /// 检查会话是否已打开且未释放。
    /// </summary>
    private void EnsureOpened()
    {
        ThrowIfDisposed();
        if (CurrentSource is null || CurrentMediaInfo is null)
        {
            var error = CreateError(PlaybackError.InvalidState, "尚未打开播放媒体。");
            NotifyFault(error);
            throw new PlaybackException(PlaybackError.InvalidState, error);
        }
    }

    /// <summary>
    /// 构建包含当前会话信息的播放错误。
    /// </summary>
    private FluxMediaError CreateError(PlaybackError playbackError, string message)
    {
        var code = playbackError switch
        {
            PlaybackError.OpenFailed => FluxMediaErrorCode.MediaOpenFailed,
            PlaybackError.RecordingFailed => FluxMediaErrorCode.RecordingFailed,
            PlaybackError.ResourceDisposed => FluxMediaErrorCode.ResourceDisposed,
            _ => FluxMediaErrorCode.InvalidState
        };
        return new FluxMediaError(code, message, ComponentName, InstanceId, State.ToString(), CurrentSource?.Uri);
    }

    /// <summary>
    /// 判断当前媒体源是否支持时间跳转。
    /// </summary>
    private bool CanSeekCurrentSource()
    {
        var source = CurrentSource;
        var info = CurrentMediaInfo;
        return source is not null && info is not null && PlaybackTimingPolicy.CanSeek(source, info.Duration);
    }

    /// <summary>
    /// 返回控制失败结果，由调用方决定如何提示。
    /// </summary>
    private static PlaybackResult ControlFailure(PlaybackError error, string message)
    {
        return PlaybackResult.Failure(error, message);
    }

    /// <summary>
    /// 重建停止和跳转共用的取消范围。
    /// </summary>
    private void ResetOperationLifetime()
    {
        _operationCts?.Dispose();
        _operationCts = new CancellationTokenSource();
    }

}
