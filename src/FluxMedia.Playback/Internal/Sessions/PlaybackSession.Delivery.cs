using FluxMedia.Core.Models;
using FluxMedia.Playback.Internal;

namespace FluxMedia.Playback;

internal sealed partial class PlaybackSession
{
    /// <summary>
    /// 限制播放进度通知频率的控制器。
    /// </summary>
    private readonly PlaybackPositionNotificationGate _positionNotifications;

    /// <summary>
    /// 视频帧。
    /// </summary>
    private readonly PlaybackVideoFrameHub _videoFrames;

    /// <summary>
    /// 显示端最新声明的 GPU 输出能力。
    /// </summary>
    private VideoOutputCapabilities _videoOutputCapabilities = new();
    internal Func<bool>? NeedsVideoFrame { get; set; }

    /// <summary>
    /// 播放位置变化时发出的通知。
    /// </summary>
    public event EventHandler<PlaybackPositionChangedEventArgs>? PositionChanged;

    /// <summary>
    /// 新视频帧可供显示时发出的通知。
    /// </summary>
    public event EventHandler<PlaybackVideoFrameEventArgs>? VideoFrameReady;

    /// <summary>
    /// 更新显示端支持的 GPU 输出能力。
    /// </summary>
    public void ConfigureVideoOutput(VideoOutputCapabilities capabilities)
    {
        if (capabilities is null)
        {
            throw new ArgumentNullException(nameof(capabilities));
        }
        Volatile.Write(ref _videoOutputCapabilities, capabilities);
    }

    /// <summary>
    /// 依次读取视频帧；跨迭代使用时需保留租约。
    /// </summary>
    public async IAsyncEnumerable<VideoFrame> ReadVideoFramesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        EnsureOpened();
        await foreach (var frame in _videoFrames.ReadVideoFramesAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return frame;
        }
    }

    private void NotifyPosition() =>
        InvokeSubscribersSafely(PositionChanged, new PlaybackPositionChangedEventArgs(CurrentTime, Duration), nameof(PositionChanged));

    internal Func<bool>? NeedsProgress { get; set; }

    private bool HasProgressSubscribers() => NeedsProgress?.Invoke() ?? PositionChanged is not null;

    internal void UpdateProgressSubscription() => _positionNotifications.UpdateSubscription();

    private void RequestProgress()
    {
        var state = _transport.Current;
        if (state.State == PlaybackState.Playing && state.Started)
            Volatile.Read(ref _pipeline)?.RequestProgress(state.Version);
    }

    private void PublishProgress()
    {
        if (HasProgressSubscribers() && _positionNotifications.ShouldPublish()) NotifyPosition();
    }

    /// <summary>
    /// 发布视频帧，并通知进度与跳转首帧。
    /// </summary>
    private void PublishVideoFrame(VideoFrame frame)
    {
        if (!frame.IsCurrent || !_transport.UpdateVideo(_transport.Current.Version, frame.Timestamp, frame.Sequence, frame))
            return;
        var accepted = _seeking.Active?.TryAccept(frame) == true;
        InvokeSubscribersSafely(VideoFrameReady, new PlaybackVideoFrameEventArgs(frame), nameof(VideoFrameReady));
        if (!frame.IsCurrent) return;
        if (accepted || State == PlaybackState.Paused) NotifyPosition();
        else PublishProgress();
    }
}
