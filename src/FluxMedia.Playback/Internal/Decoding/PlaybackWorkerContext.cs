using FluxMedia.Core.Models;

namespace FluxMedia.Playback.Internal;

/// <summary>管线固定的输入属性，以及对同一会话时间线的只读访问和就绪通知。</summary>
internal sealed class PlaybackWorkerContext(MediaSource source, Guid instanceId, bool isLive,
    PlaybackTimingMode timingMode, IPlaybackTimeline timeline)
{
    public MediaSource Source { get; } = source;
    public Guid InstanceId { get; } = instanceId;
    public bool IsLive { get; } = isLive;
    public PlaybackTimingMode TimingMode { get; } = timingMode;
    public IPlaybackTimeline Timeline { get; } = timeline;
    public PlaybackSnapshot Current => Timeline.Current;

    // 未完成设备初始化时只使用启动保护上限。初始化成功后采用实际的写入预算。
    public const int MaxPrerollMs = 200;
    public volatile bool HasAudioOutput;
    public volatile int AudioPrerollMs = MaxPrerollMs;
}
