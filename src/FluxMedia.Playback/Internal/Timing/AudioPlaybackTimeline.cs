namespace FluxMedia.Playback.Internal;

/// <summary>
/// 将不同倍速的设备缓冲映射回媒体时间。
/// </summary>
internal sealed class AudioPlaybackTimeline
{
    private TimeSpan? _expectedInput;
    private TimeSpan _discardUntil;
    public bool SegmentPending { get; private set; }

    /// <summary>
    /// 尚可能停留在设备中的倍速分段。
    /// </summary>
    private readonly LinkedList<(double WallStart, double MediaStart, double Rate)> _segments = new();
    /// <summary>
    /// 累计写入的设备时长。
    /// </summary>
    private double _writtenSeconds;
    /// <summary>
    /// 累计输出对应的媒体位置。
    /// </summary>
    private double _mediaSeconds;

    public bool HasWritten => _writtenSeconds > 0;
    public TimeSpan NextPosition => PlaybackClock.MediaTime(_mediaSeconds);

    // 丢弃严重过期的采样时，设备写入量保持不变，下一段从新的媒体位置开始。
    public void Skip(double mediaSeconds)
    {
        _mediaSeconds += mediaSeconds;
        _lastRate = 0;
    }

    /// <summary>
    /// 最近写入的倍速。
    /// </summary>
    private double _lastRate = 1;

    /// <summary>
    /// 清除 Seek 前的时钟映射。
    /// </summary>
    public void Reset()
    {
        DiscardOutput();
        _mediaSeconds = 0;
        _expectedInput = null;
        _discardUntil = TimeSpan.Zero;
        SegmentPending = false;
    }

    // 设备队列全部过期时，输入 PTS 和下一块 PCM 的起点仍然有效。
    public void DiscardOutput()
    {
        _segments.Clear();
        _writtenSeconds = 0;
        _lastRate = 1;
    }

    // 输入按原始采样区间比较，不能拿滤镜仍未输出的 PCM 时长判断断档。
    public bool HasDiscontinuity(TimeSpan start, TimeSpan tolerance) =>
        _expectedInput is { } expected && (start - expected).Duration() > tolerance;

    public void AcceptInput(TimeSpan start, TimeSpan end, TimeSpan target, bool discontinuity, bool live)
    {
        if (_expectedInput is null || discontinuity)
        {
            _discardUntil = !live && _expectedInput is { } previous && previous > target ? previous : target;
            _mediaSeconds = start.TotalSeconds;
            _lastRate = 0;
            SegmentPending = true;
        }
        _expectedInput = live || !_expectedInput.HasValue || end > _expectedInput.Value ? end : _expectedInput;
    }

    // 跨越 Seek 目标或与上段重叠的第一块 PCM 只保留有效后缀。
    public int TrimLeadingSamples(int samples, int sampleRate, double rate)
    {
        if (!SegmentPending) return 0;
        var before = (_discardUntil.TotalSeconds - _mediaSeconds) * sampleRate / rate;
        var skip = (int)Math.Clamp(Math.Ceiling(before - 0.001), 0, samples);
        if (skip > 0) Skip(skip * rate / sampleRate);
        return skip;
    }

    /// <summary>
    /// 记录本次 PCM 的设备时长与倍速。
    /// </summary>
    public void Append(double seconds, double rate, double mediaSeconds)
    {
        SegmentPending = false;
        // 只在变速时增加分段，普通音频帧不分配节点。
        if (_segments.Count == 0 || _lastRate != rate)
        {
            _segments.AddLast((_writtenSeconds, _mediaSeconds, rate));
        }
        _lastRate = rate;
        _writtenSeconds += seconds;
        _mediaSeconds += mediaSeconds;
    }

    /// <summary>
    /// 扣除设备缓冲，并返回当前可听位置和倍速。
    /// </summary>
    public TimeSpan? GetPosition(TimeSpan pending, out double rate)
    {
        rate = 1;
        if (_segments.Count == 0)
            return null;
        var played = Math.Max(0, _writtenSeconds - pending.TotalSeconds);
        while (_segments.First?.Next is { } next && next.Value.WallStart <= played)
        {
            _segments.RemoveFirst();
        }
        var segment = _segments.First!.Value;
        rate = segment.Rate;
        return PlaybackClock.MediaTime(segment.MediaStart + (played - segment.WallStart) * rate);
    }
}
