using FluxMedia.Core.Errors;
using FluxMedia.Core.Models;
using FluxMedia.Playback.Internal;

namespace FluxMedia.Playback;

internal sealed partial class PlaybackSession
{
    /// <summary>
    /// 跨管线保管录制器与预约状态。
    /// </summary>
    private readonly PlaybackRecordingController _recording = new();
    /// <summary>
    /// 管线锁内停止录制，不重复进入锁。
    /// </summary>
    private async ValueTask<PlaybackResult> StopRecordingCoreAsync(CancellationToken cancellationToken)
    {
        if (!_recording.HasRecording)
            return PlaybackResult.Success();
        var result = await _recording.StopAsync(Demuxer, cancellationToken).ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            NotifyFault(CreateError(result.Error, result.Message ?? "录制收尾失败。"));
        }
        return result;
    }

    /// <summary>
    /// 在统一管线锁内启动或预约录制。
    /// </summary>
    public async ValueTask<PlaybackResult> StartRecordingAsync(PlaybackRecordingOptions options, CancellationToken cancellationToken = default)
    {
        EnsureOpened();
        await _pipelineMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (CurrentMediaInfo?.HasVideo != true)
                return ControlFailure(PlaybackError.RecordingFailed, "当前媒体没有视频流。");
            if (State is PlaybackState.Created or PlaybackState.Opening or PlaybackState.Failed or PlaybackState.Stopping or PlaybackState.Disposed)
                return ControlFailure(PlaybackError.InvalidState, "当前状态无法开始录制。");
            var result = await _recording.StartAsync(options, Demuxer).ConfigureAwait(false);
            if (!result.IsSuccess)
                FluxEngine.Logger.Error(ComponentName, $"SessionId={InstanceId} Event=RecordingStartFailed Message={result.Message}");
            return result;
        }
        finally { _pipelineMutationGate.Release(); }
    }

    /// <summary>
    /// 在统一管线锁内停止录制并封装文件。
    /// </summary>
    public async ValueTask<PlaybackResult> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        await _pipelineMutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await StopRecordingCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally { _pipelineMutationGate.Release(); }
    }

    /// <summary>
    /// 录制业务状态通知，不依赖播放进度或诊断查询。
    /// </summary>
    public event Action? RecordingChanged
    {
        add => _recording.StateChanged += value;
        remove => _recording.StateChanged -= value;
    }

    /// <summary>
    /// 读取实际录制状态，不访问输出文件。
    /// </summary>
    public PlaybackRecordingState RecordingState => _recording.GetResult().State;

    /// <summary>
    /// 清理完成后显式反馈录制失败。
    /// </summary>
    private void ThrowIfRecordingStopFailed(PlaybackResult result)
    {
        if (!result.IsSuccess)
        {
            throw new PlaybackException(result.Error, CreateError(result.Error, result.Message ?? "录制收尾失败。"));
        }
    }
}
