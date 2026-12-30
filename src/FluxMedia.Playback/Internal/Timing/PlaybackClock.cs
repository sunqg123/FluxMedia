using System.Diagnostics;

namespace FluxMedia.Playback.Internal;

/// <summary>
/// 会话内唯一的单调媒体时钟，定位时重新设置起点。暂停保留媒体位置，变速只影响之后的时间。
/// </summary>
internal sealed class PlaybackClock
{
    private readonly Func<long> _now;
    private long _origin;
    private long _delayTicks;
    private TimeSpan _position;
    private double _rate = 1;
    private bool _started;
    private bool _paused;

    public PlaybackClock(bool paused = false, Func<long>? now = null)
    {
        _paused = paused;
        _now = now ?? Stopwatch.GetTimestamp;
    }

    public void SetPaused(bool paused)
    {
        if (paused == _paused) return;
        var now = _now();
        Rebase(now);
        _paused = paused;
    }

    public void SetRate(double rate)
    {
        if (_rate == rate) return;
        var now = _now();
        Rebase(now);
        _rate = rate;
    }

    // 起点由会话按当前代次显式指定。查询时间不会启动或重置时钟。
    public void Start(TimeSpan position, double rate, TimeSpan delay = default)
    {
        _position = position;
        _origin = _now();
        _rate = rate;
        _delayTicks = ToTicks(delay);
        _started = true;
    }

    public TimeSpan Position => Read(out _);

    public TimeSpan Read(out TimeSpan remaining)
    {
        var now = _now();
        remaining = TimeSpan.FromSeconds(Remaining(now) / (double)Stopwatch.Frequency);
        return PositionAt(now);
    }

    // 只能提前尚未到达的启动时刻，运行中的时间绝不回退。
    public void ShortenDelay(TimeSpan delay)
    {
        Rebase(_now());
        _delayTicks = Math.Min(_delayTicks, ToTicks(delay));
    }

    private static long ToTicks(TimeSpan value) => (long)(Math.Max(0, value.TotalSeconds) * Stopwatch.Frequency);

    private long Remaining(long now) => _paused ? _delayTicks : Math.Max(0, _delayTicks - (now - _origin));

    private void Rebase(long now)
    {
        _position = PositionAt(now);
        _delayTicks = Remaining(now);
        _origin = now;
    }

    private TimeSpan PositionAt(long now) => !_started || _paused ? _position
        : MediaTime(_position.TotalSeconds + Math.Max(0L, now - _origin - _delayTicks) / (double)Stopwatch.Frequency * _rate);

    /// <summary>
    /// 转换媒体时间，防止极端倍速使时间数值溢出。
    /// </summary>
    public static TimeSpan MediaTime(double seconds)
    {
        if (seconds <= 0)
            return TimeSpan.Zero;
        if (seconds >= TimeSpan.MaxValue.TotalSeconds)
            return TimeSpan.MaxValue;
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// 根据计时器刻度计算已用时间。
    /// </summary>
    public static TimeSpan ElapsedSince(long startedAt)
    {
        return TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - startedAt) / (double)Stopwatch.Frequency);
    }
}
