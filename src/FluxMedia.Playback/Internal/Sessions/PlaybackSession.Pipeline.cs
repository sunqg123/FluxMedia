using FluxMedia.FFmpeg.Pipeline;
using LogConverge.Sharp;
using FluxMedia.Core.Models;
using FluxMedia.Playback.Internal;

namespace FluxMedia.Playback;

internal sealed partial class PlaybackSession
{
    /// <summary>
    /// 当前唯一的资源管线。
    /// </summary>
    private PlaybackPipeline? _pipeline;

    private enum RestartReason { Normal, ResumePreview, NetworkRecovery }
    /// <summary>
    /// 当前管线的解复用及录制入口。
    /// </summary>
    private FFmpegSharedDemuxer? Demuxer => _pipeline?.Demuxer;
    /// <summary>
    /// 创建新一代管线，旧代通知不会再写入当前会话。
    /// </summary>
    private PlaybackPipeline CreatePipeline(TimeSpan position)
    {
        PlaybackPipeline? pipeline = null;
        var callbacks = new PlaybackPipelineCallbacks(_transport, () => _volume, () => _isMuted,
            () => Volatile.Read(ref _videoOutputCapabilities),
            () => _seeking.Active is not null || WorkersPaused() || _videoFrames.HasReaders
                || (NeedsVideoFrame?.Invoke() ?? true),
            (timestamp, version, sequence) =>
            {
                // 隐藏时只更新诊断位置，不在解码线程派发事件或逐帧唤醒交付线程。
                if (ReferenceEquals(_pipeline, pipeline)) _transport.UpdateVideo(version, timestamp, sequence);
            },
            version =>
            {
                var request = _transport.Current;
                if (ReferenceEquals(_pipeline, pipeline) && version == request.Version &&
                    request.FrameEpoch.IsCurrent && request.PlayIntent && request.Started)
                    PublishProgress();
            },
            frame =>
            {
                if (ReferenceEquals(_pipeline, pipeline)) PublishVideoFrame(frame);
            },
            frame =>
            {
                // 上一次事件可能还未返回。新目标已经进入有效的交付槽，不能让订阅者耗时触发解码重建。
                if (ReferenceEquals(_pipeline, pipeline) && _seeking.Active is { } seek &&
                    _transport.UpdateVideo(_transport.Current.Version, frame.Timestamp, frame.Sequence, frame))
                    seek.TryAccept(frame);
            });
        pipeline = new PlaybackPipeline(CurrentSource!, _currentOptions, InstanceId, position, _videoFrames, callbacks, _operationCts!.Token, _rates, _forceSoftware, _audioLifetime);
        _pipeline = pipeline;
        return pipeline;
    }
    /// <summary>
    /// 启动管线并独立观察其完成状态。
    /// </summary>
    private void StartPipeline(PlaybackPipeline pipeline)
    {
        pipeline.Start();
        _ = ObservePipelineAsync(pipeline);
    }
    /// <summary>
    /// 退役并收集清理错误，由调用方完成状态迁移后反馈。
    /// </summary>
    private async Task<Exception?> RetirePipelineAsync()
    {
        var pipeline = _pipeline;
        _pipeline = null;
        if (pipeline is null)
            return null;
        _rates.Retire(preservePending: true);
        var errors = new List<Exception>();
        try
        {
            await pipeline.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception exception) { errors.Add(exception); }
        try
        {
            _videoFrames.ClearPublicOutput();
        }
        catch (Exception exception) { errors.Add(exception); }
        if (errors.Count == 0)
            return null;
        var failure = new AggregateException("播放管线退役时发生资源清理错误。", errors);

        return failure;
    }

    /// <summary>
    /// 只由当前代触发完成、失败和恢复，通知与公开控制共享一把锁。
    /// </summary>
    private async Task ObservePipelineAsync(PlaybackPipeline pipeline)
    {
        Exception? failure = null;
        try
        {
            var completion = pipeline.Completion!;
            await completion.ConfigureAwait(false);
        }
        catch (Exception exception) { failure = exception; }
        if (!ReferenceEquals(_pipeline, pipeline) || _operationCts?.IsCancellationRequested != false || IsDisposed)
            return;
        if (failure is OperationCanceledException && pipeline.IsCanceled)
            return;
        if (failure is not null && !pipeline.HasControlFailure && CurrentSource?.Kind == MediaSourceKind.NetworkStream && pipeline.Demuxer.HasFailed)
        {
            await TryRecoverNetworkPlaybackAsync(pipeline, failure.Message).ConfigureAwait(false);
            return;
        }
        await _pipelineMutationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_pipeline, pipeline) || _operationCts?.IsCancellationRequested != false || IsDisposed)
                return;
            if (failure is not null && pipeline.HardwareFailed && !_forceSoftware && !pipeline.HasControlFailure
                && _currentOptions.VideoAcceleration == VideoAccelerationMode.Auto && (CanSeekCurrentSource() || IsLive))
            {
                _forceSoftware = true;
                var token = OperationToken;
                var position = IsLive ? TimeSpan.Zero : CurrentTime;
                try
                {
                    FluxEngine.Logger.Warning(ComponentName,
                        $"SessionId={InstanceId} Event=HardwareRuntimeFallback Position={position} Reason={failure.Message}");
                    await RestartPlaybackWorkerCoreAsync(position, _transport.Current.PlayIntent, token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception recovery)
                {
                    failure = new AggregateException("硬件解码失败且软件重建失败。", failure, recovery);
                    if (State == PlaybackState.Stopped)
                    {
                        NotifyFault(CreateError(PlaybackError.PlayFailed, failure.Message), failure);
                        return;
                    }
                }
            }
            await StopRecordingCoreAsync(CancellationToken.None).ConfigureAwait(false);
            if (failure is null)
            {
                // 最后一帧时间戳可能早于容器末尾，完成事件应读取到实际终点。
                var duration = Duration;
                await TransitionAsync(PlaybackState.Completed).ConfigureAwait(false);
                if (duration.HasValue)
                    InvokeSubscribersSafely(PositionChanged, new PlaybackPositionChangedEventArgs(CurrentTime, duration), nameof(PositionChanged));
            }
            else
            {
                var cleanup = await RetirePipelineAsync().ConfigureAwait(false);
                if (cleanup is not null)
                    failure = new AggregateException("播放失败，管线清理也发生错误。", failure, cleanup);
                if (State != PlaybackState.Failed)
                {
                    _rates.Retire(preservePending: false);
                    await TransitionAsync(PlaybackState.Failed).ConfigureAwait(false);
                    NotifyFault(CreateError(PlaybackError.PlayFailed, $"播放失败：{failure.Message}"), failure);
                }
            }
        }
        finally { _pipelineMutationGate.Release(); }
    }

    /// <summary>
    /// 录制器由会话接管，管线重建失败后仍可继续下一次恢复。
    /// </summary>
    private async Task RestartPlaybackWorkerCoreAsync(TimeSpan startPosition, bool resumePlaying, CancellationToken cancellationToken,
        RestartReason reason = RestartReason.Normal)
    {
        _recording.Detach(Demuxer);
        var retiredFailure = await RetirePipelineAsync().ConfigureAwait(false);
        if (retiredFailure is not null)
        {
            await StopRecordingCoreAsync(CancellationToken.None).ConfigureAwait(false);
            await TransitionAsync(PlaybackState.Stopping).ConfigureAwait(false);
            await TransitionAsync(PlaybackState.Stopped).ConfigureAwait(false);
            NotifyFault(CreateError(PlaybackError.PlayFailed, "重建前的管线清理失败。"), retiredFailure);
            throw retiredFailure;
        }
        cancellationToken.ThrowIfCancellationRequested();
        var readPosition = reason == RestartReason.ResumePreview && _transport.Current.ReadFromOrigin
            ? TimeSpan.Zero : startPosition;
        if (reason == RestartReason.ResumePreview) _transport.Begin(startPosition, true);
        else BeginTimeline(startPosition, resumePlaying);
        try
        {
            var pipeline = CreatePipeline(readPosition);
            await pipeline.PrepareAsync(cancellationToken).ConfigureAwait(false);
            await _recording.AttachAsync(pipeline.Demuxer).ConfigureAwait(false);
            if (State is PlaybackState.Ready or PlaybackState.Stopped or PlaybackState.Completed or PlaybackState.Paused)
                await TransitionAsync(resumePlaying ? PlaybackState.Playing : PlaybackState.Paused, cancellationToken).ConfigureAwait(false);
            StartPipeline(pipeline);
        }
        catch (Exception exception)
        {
            var cleanup = await RetirePipelineAsync().ConfigureAwait(false);
            // 重连尝试失败不等于用户停止。保留原状态，交给重试循环决定恢复或最终失败。
            if (reason != RestartReason.NetworkRecovery && _operationCts?.IsCancellationRequested == false)
            {
                await TransitionAsync(PlaybackState.Stopping).ConfigureAwait(false);
                await TransitionAsync(PlaybackState.Stopped).ConfigureAwait(false);
            }
            if (cleanup is not null)
                throw new AggregateException("管线重建失败，清理也发生错误。", exception, cleanup);
            throw;
        }
    }

    /// <summary>
    /// 重建失效的网络播放管线。
    /// </summary>
    private async Task TryRecoverNetworkPlaybackAsync(PlaybackPipeline failedPipeline, string reason)
    {
        var operation = _operationCts;
        if (operation is null || operation.IsCancellationRequested)
            return;
        CancellationToken operationToken;
        try
        {
            operationToken = operation.Token;
        }
        catch (ObjectDisposedException) { return; }
        var gateEntered = false;
        try
        {
            await _pipelineMutationGate.WaitAsync(operationToken).ConfigureAwait(false);
            gateEntered = true;
            // 获取锁后重新校验，防止旧管线重复恢复或覆盖新媒体。
            if (!ReferenceEquals(_pipeline, failedPipeline) || !ReferenceEquals(_operationCts, operation) || IsDisposed || State is PlaybackState.Stopping or PlaybackState.Stopped or PlaybackState.Disposed or PlaybackState.Failed)
                return;

            var attempt = 0;
            var maxAttempts = Math.Max(0, _currentOptions.NetworkReconnectAttempts);
            var resumePlaying = _transport.Current.PlayIntent;
            var startPosition = CanSeekCurrentSource() ? CurrentTime : TimeSpan.Zero;
            while (_currentOptions.Network.ReconnectEnabled && attempt < maxAttempts)
            {
                operationToken.ThrowIfCancellationRequested();
                attempt++;
                FluxEngine.Logger.Warning(ComponentName,
                    $"SessionId={InstanceId} Event=NetworkRecoveryStart Attempt={attempt} Reason={reason} ResumePlaying={resumePlaying} Start={startPosition}");
                try
                {
                    await RestartPlaybackWorkerCoreAsync(startPosition, resumePlaying, operationToken, RestartReason.NetworkRecovery).ConfigureAwait(false);
                    FluxEngine.Logger.Info(ComponentName, $"SessionId={InstanceId} Event=NetworkRecovered Attempt={attempt}");
                    return;
                }
                catch (OperationCanceledException) when (operationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    reason = ex.Message;
                    FluxEngine.Logger.Write(LogLevel.Warning, ComponentName,
                        $"SessionId={InstanceId} Event=NetworkRecoveryAttemptFailed Attempt={attempt}", ex);
                    if (attempt < maxAttempts)
                        await Task.Delay(_currentOptions.Network.ReconnectDelay, operationToken).ConfigureAwait(false);
                }
            }

            operationToken.ThrowIfCancellationRequested();
            await StopRecordingCoreAsync(CancellationToken.None).ConfigureAwait(false);
            var cleanup = await RetirePipelineAsync().ConfigureAwait(false);

            _rates.Retire(preservePending: false);
            await TransitionAsync(PlaybackState.Failed, operationToken).ConfigureAwait(false);
            Exception failure = new IOException(reason);
            if (cleanup is not null)
                failure = new AggregateException("网络恢复失败，管线清理也发生错误。", failure, cleanup);
            NotifyFault(CreateError(PlaybackError.PlayFailed, "网络播放恢复失败，已达到重试上限或关闭了重连。"), failure);
        }
        catch (OperationCanceledException) when (operationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (gateEntered && !IsDisposed && !operationToken.IsCancellationRequested)
            {
                _rates.Retire(preservePending: false);
                await TransitionAsync(PlaybackState.Failed).ConfigureAwait(false);
                NotifyFault(CreateError(PlaybackError.PlayFailed, "网络播放恢复失败。"), ex);
            }
        }
        finally
        {
            if (gateEntered)
                _pipelineMutationGate.Release();
        }
    }
}
