using System.Diagnostics;
using FluxMedia.Core.Models;
using FluxMedia.Playback.Internal;

namespace FluxMedia.Playback;

internal sealed partial class PlaybackSession
{
    /// <summary>
    /// 独立管理跳转请求合并。
    /// </summary>
    private readonly PlaybackSeekController _seeking;

    /// <summary>
    /// 跳转执行与打开、播放、停止、重连共用管线锁。
    /// </summary>
    private Task<PlaybackResult> ExecuteQueuedSeekAsync(List<SeekRequest> batch, CancellationToken lifetime)
        => ExecuteSerializedSeekAsync(batch, lifetime);

    private async Task<PlaybackResult> ExecuteSerializedSeekAsync(List<SeekRequest>? batch, CancellationToken lifetime,
        TimeSpan exactTarget = default, CancellationToken caller = default)
    {
        using var linked = caller.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(lifetime, caller) : null;
        var cancellationToken = linked?.Token ?? lifetime;
        var completion = _rates.Suspend(out var pendingRate);
        try
        {
            await WaitForRateBarrierAsync(completion, cancellationToken).ConfigureAwait(false);
            await _pipelineMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!CanSeek) return ControlFailure(PlaybackError.NotSeekable, "当前媒体不允许调整播放进度。");
                var seek = _seeking.Begin(batch, exactTarget);
                _rates.DiscardBeforeSeek(pendingRate);
                return await ExecuteSeekAsync(seek, !seek.Exact && _transport.Current.PlayIntent, lifetime).ConfigureAwait(false);
            }
            finally
            {
                _pipelineMutationGate.Release();
            }
        }
        finally
        {
            _rates.Resume();
        }
    }

    /// <summary>
    /// 跳转到指定媒体时间。
    /// </summary>
    public async ValueTask<PlaybackResult> SeekAsync(TimeSpan position, CancellationToken cancellationToken = default)
    {
        EnsureOpened();
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanSeek)
        {
            return PlaybackResult.Failure(PlaybackError.NotSeekable, IsLive ? "直播流不允许调整播放进度。" : "当前媒体尚不支持时间跳转。");
        }

        var target = ClampPosition(position);
        // 普通定位始终按目标所在的帧区间选帧，不依赖之前是否构建过索引。
        return await _seeking.Enqueue(target, OperationToken, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 执行跳转并等待首帧恢复。
    /// </summary>
    private async Task<PlaybackResult> ExecuteSeekAsync(PlaybackSeekFrame seek, bool resumePlaying, CancellationToken cancellationToken)
    {
        var target = seek.Target;
        var previousPosition = CurrentTime;
        var recordingSuspended = false;
        try
        {
            await TransitionAsync(PlaybackState.Seeking, cancellationToken).ConfigureAwait(false);
            _videoFrames.ClearPublicOutput();
            if (_recording.HasRecording && Demuxer is { } demuxer)
            {
                demuxer.SuspendRecordingForDiscontinuity();
                recordingSuspended = true;
            }
            if (!seek.Exact && IsAtDurationEnd(target))
            {
                ApplyTerminalSeek(target);
                Demuxer?.ResumeRecordingAfterDiscontinuity();
                recordingSuspended = false;
                await TransitionAsync(resumePlaying ? PlaybackState.Completed : PlaybackState.Paused, cancellationToken).ConfigureAwait(false);
                return PlaybackResult.Success();
            }

            if (!await TryDemuxerSeekAsync(target, resumePlaying, cancellationToken).ConfigureAwait(false))
            {
                await RestartPlaybackWorkerCoreAsync(target, resumePlaying, cancellationToken).ConfigureAwait(false);
                _seeking.SetPath(PlaybackSeekPath.FullRestart, null);
            }

            Demuxer?.ResumeRecordingAfterDiscontinuity();
            recordingSuspended = false;

            var ready = await WaitForSeekFirstFrameOrRecoverAsync(target, resumePlaying, cancellationToken).ConfigureAwait(false);
            if (!ready)
            {
                // 目标未交付，不能发布成功位置或继续运行一条已失效的时间线。
                _recording.Detach(Demuxer);
                var cleanup = await RetirePipelineAsync().ConfigureAwait(false);
                _transport.Begin(previousPosition, false);
                await RestorePostSeekStateAsync(false).ConfigureAwait(false);
                if (cleanup is not null) throw cleanup;
                return PlaybackResult.Failure(PlaybackError.SeekFailed, "Seek 后未能恢复视频首帧。");
            }
            if (resumePlaying && _transport.Current.PreviewOnly)
            {
                // 查帧已经完成。以无预览的正常播放代重新读包，允许音频片头按反压启动。
                await RestartPlaybackWorkerCoreAsync(target, true, cancellationToken, RestartReason.ResumePreview).ConfigureAwait(false);
                _seeking.SetPath(PlaybackSeekPath.FullRestart, null);
            }
            await RestorePostSeekStateAsync(resumePlaying).ConfigureAwait(false);
            return PlaybackResult.Success();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            if (_pipeline?.IsCanceled == false && !_transport.Current.FrameEpoch.IsCurrent)
                ApplyActiveDecoderResync(CurrentTime, resumePlaying);
            await RestorePostSeekStateAsync(resumePlaying).ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (recordingSuspended)
            {
                Demuxer?.ResumeRecordingAfterDiscontinuity();
            }
            _seeking.Complete(seek);
        }
    }

    /// <summary>
    /// 判断目标位置是否已到媒体末尾。
    /// </summary>
    private bool IsAtDurationEnd(TimeSpan target)
    {
        return Duration.HasValue && target >= Duration.Value;
    }

    /// <summary>
    /// 处理跳转到媒体末尾时的位置和暂停状态。
    /// </summary>
    private void ApplyTerminalSeek(TimeSpan target)
    {
        _pipeline?.Cancel();
        _transport.Begin(target, false);
        _videoFrames.ResetPublicOutput();
        NotifyPosition();
        _seeking.SetPath(PlaybackSeekPath.EndOfMedia, null);
    }

    /// <summary>
    /// 按原始播放意图恢复跳转后的状态。
    /// </summary>
    private async Task RestorePostSeekStateAsync(bool resumePlaying)
    {
        if (State is PlaybackState.Stopping or PlaybackState.Stopped or PlaybackState.Disposed || _operationCts?.IsCancellationRequested == true)
        {
            return;
        }

        if (State == PlaybackState.Seeking)
        {
            await TransitionAsync(resumePlaying ? PlaybackState.Playing : PlaybackState.Paused, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 尝试让现有解复用器定位到目标时间。
    /// </summary>
    private async Task<bool> TryDemuxerSeekAsync(TimeSpan target, bool resumePlaying, CancellationToken cancellationToken)
    {
        var demuxer = Demuxer;
        if (demuxer is null || _pipeline is not { IsCanceled: false, Completion.IsCompleted: false })
            return false;
        try
        {
            var demuxStartedAt = Stopwatch.GetTimestamp();
            await demuxer.SeekAsync(target, cancellationToken).ConfigureAwait(false);
            var demuxElapsed = PlaybackClock.ElapsedSince(demuxStartedAt);
            ApplyActiveDecoderResync(target, resumePlaying);
            _seeking.SetPath(PlaybackSeekPath.Demuxer, demuxElapsed);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// 通知音视频解码器清空旧状态并重新同步。
    /// </summary>
    private void ApplyActiveDecoderResync(TimeSpan position, bool resumePlaying)
    {
        var request = BeginTimeline(position, resumePlaying);
        _rates.Resync(request.Version);
        Demuxer?.NotifyControlChanged();
    }

    private PlaybackSnapshot BeginTimeline(TimeSpan position, bool resumePlaying)
    {
        return _transport.Begin(position, resumePlaying, _seeking.Active);
    }

    /// <summary>
    /// 等待跳转首帧，超时时重建管线恢复。
    /// </summary>
    private async Task<bool> WaitForSeekFirstFrameOrRecoverAsync(TimeSpan target, bool resumePlaying, CancellationToken cancellationToken)
    {
        if (CurrentMediaInfo?.HasVideo != true)
        {
            return true;
        }

        if (await _seeking.WaitForFirstFrameAsync(_pipeline?.Completion, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }
        if (_pipeline?.HardwareFailed == true && !_forceSoftware)
            _forceSoftware = true;
        else if (_seeking.Operation.Path is PlaybackSeekPath.FullRestart or PlaybackSeekPath.FullRestartRecovery)
        {
            return false;
        }

        _seeking.MarkRecoveryAttempted();
        await RestartPlaybackWorkerCoreAsync(target, resumePlaying, cancellationToken).ConfigureAwait(false);
        _seeking.SetPath(PlaybackSeekPath.FullRestartRecovery, null);
        return await _seeking.WaitForFirstFrameAsync(_pipeline?.Completion, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 将跳转目标限制在有效媒体范围内。
    /// </summary>
    private TimeSpan ClampPosition(TimeSpan position)
    {
        if (position < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        if (Duration.HasValue && position > Duration.Value)
        {
            return Duration.Value;
        }

        return position;
    }
}
