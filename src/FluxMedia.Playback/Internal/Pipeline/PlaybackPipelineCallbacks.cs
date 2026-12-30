using FluxMedia.Core.Models;

namespace FluxMedia.Playback.Internal;

/// <summary>
/// 一次管线读取的状态和通知回调。
/// </summary>
/// <param name="Timeline">会话提供的时间读取与轨道通知入口。</param>
/// <param name="Volume">读取音量。</param>
/// <param name="IsMuted">读取静音状态。</param>
/// <param name="VideoCapabilities">读取显示端能力。</param>
/// <param name="NeedsFrame">查询显示端是否需要转换下一帧。</param>
/// <param name="AdvancePosition">未转换的帧仍按时间戳推进进度。</param>
/// <param name="NotifyProgress">按订阅请求派发进度。</param>
/// <param name="PublishFrame">发布当前管线的帧。</param>
/// <param name="AcceptPendingSeek">交付被前一次通知占用时确认新目标。不能调用外部代码。</param>
internal sealed record PlaybackPipelineCallbacks(
    IPlaybackTimeline Timeline,
    Func<double> Volume,
    Func<bool> IsMuted,
    Func<VideoOutputCapabilities> VideoCapabilities,
    Func<bool> NeedsFrame,
    Action<TimeSpan, long, long> AdvancePosition,
    Action<long> NotifyProgress,
    Action<VideoFrame> PublishFrame,
    Action<VideoFrame> AcceptPendingSeek);
