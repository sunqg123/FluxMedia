using FluxMedia.Core.Models;

namespace FluxMedia.Playback.Internal;

internal enum PlaybackPhase { Inactive, Seeking, Preparing, InputBlocked, Running, Paused, Draining }

/// <summary>一次发布状态、用户意图、倍速及数据代次。只有定位和重建才替换帧代次。</summary>
internal sealed record PlaybackSnapshot(
    long Version, TimeSpan Position, VideoFrameEpoch FrameEpoch, bool ExactFrame,
    PlaybackState State, PlaybackPhase Phase, bool PlayIntent, double Rate)
{
    // 找画面时若必须越过音频容量，当前代只能预览。恢复时从目标重读，绝不播放不连续的队列。
    public bool PreviewOnly { get; init; }
    public bool ReadFromOrigin { get; init; }
    public bool Started => Phase is PlaybackPhase.Running or PlaybackPhase.Paused or PlaybackPhase.Draining;
    public bool IsPaused => !PlayIntent || Phase == PlaybackPhase.Seeking;
    public bool HoldVideo => Phase == PlaybackPhase.Seeking ||
        (!PlayIntent && (State != PlaybackState.Seeking || FrameEpoch.IsVideoReady));
}

/// <summary>解码器只能查询时间、等待控制变化或报告轨道进展。</summary>
internal interface IPlaybackTimeline
{
    PlaybackSnapshot Current { get; }
    TimeSpan Read(out TimeSpan lead);
    void VideoReady(long version, TimeSpan timestamp, bool live, int prerollMs);
    void AudioReady(long version, TimeSpan delay);
    bool TryEnterPreview(long version);
    void InputBlocked(long version);
    void AudioPending(long version, TimeSpan? liveTimestamp);
    void VideoEnded(long version);
    void Wait(PlaybackSnapshot observed, CancellationToken token, int milliseconds = Timeout.Infinite);
    void Wake();
}
