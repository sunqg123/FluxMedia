using System.Diagnostics;

namespace FluxMedia.Playback.Internal;

/// <summary>只判断时间和缓存条件。工作线程负责可取消等待，同代起播协调器负责时钟。</summary>
internal sealed class PlaybackScheduler(PlaybackWorkerContext context, VideoPlaybackWorkerCallbacks callbacks,
    TimeSpan minBufferDuration, TimeSpan maxLowLatencyDelay)
{
    private long? _bufferingStartedAt;
    private long? _lastScheduledAt;

    public void Reset()
    {
        _bufferingStartedAt = null;
        _lastScheduledAt = null;
    }

    public bool NeedsBuffer()
    {
        if (_lastScheduledAt.HasValue || minBufferDuration <= TimeSpan.Zero ||
            context.TimingMode == PlaybackTimingMode.RealtimeLowLatency || callbacks.BufferedPacketCount() == 0)
            return false;
        var buffered = callbacks.BufferedDuration();
        if (buffered <= TimeSpan.Zero || buffered >= minBufferDuration) return false;
        _bufferingStartedAt ??= Stopwatch.GetTimestamp();
        return PlaybackClock.ElapsedSince(_bufferingStartedAt.Value) < minBufferDuration;
    }

    public VideoFrameSchedulingAction Decide(TimeSpan distance, TimeSpan duration, bool nextKnown, double rate, out int waitMs)
    {
        waitMs = 0;
        var realtime = rate == 1 && context.TimingMode == PlaybackTimingMode.RealtimeLowLatency;
        // 距离和帧长都换算为实际等待时间。长时间静止的 VFR 画面在覆盖区间内不能丢弃。
        var untilMs = distance.TotalMilliseconds / rate;
        var frameMs = duration.TotalMilliseconds / rate;
        if (_lastScheduledAt is { } last)
        {
            var held = PlaybackClock.ElapsedSince(last);
            var catchUp = realtime && held < maxLowLatencyDelay && callbacks.BufferedPacketCount() > 1
                && callbacks.BufferedDuration() > maxLowLatencyDelay;
            // 下一幅已解码时按实际覆盖区间追赶。没有后继 PTS 时才用保守的帧长估计。
            var expired = realtime ? untilMs < -Math.Max(50, maxLowLatencyDelay.TotalMilliseconds)
                : nextKnown ? distance.Ticks <= -duration.Ticks
                : untilMs < -Math.Max(frameMs, Math.Clamp(2 * frameMs, 20, 100));
            if (held.TotalMilliseconds < 250 && (catchUp || expired))
                return VideoFrameSchedulingAction.Drop;
        }
        if (!realtime && untilMs > 1)
        {
            // 时间线在暂停、变速、取消和切代时主动唤醒，无需每 20ms 轮询长间隔。
            waitMs = (int)Math.Min(untilMs, int.MaxValue);
            return VideoFrameSchedulingAction.Wait;
        }
        _lastScheduledAt = Stopwatch.GetTimestamp();
        return VideoFrameSchedulingAction.Present;
    }
}
