using System.Diagnostics;
using FluxMedia.Playback;
using FFmpeg.AutoGen;
using System.Threading.Channels;

namespace FluxMedia.FFmpeg.Pipeline;

/// <summary>
/// 缓存音视频包并跟踪缓冲时间。
/// </summary>
internal sealed unsafe partial class FFmpegPacketQueue : IDisposable
{
    /// <summary>
    /// 缓存音视频数据包的有界队列。
    /// </summary>
    private readonly Channel<FFmpegPacketLease> _channel;

    /// <summary>
    /// 出队时同步更新缓冲水位的读取器。
    /// </summary>
    private readonly ChannelReader<FFmpegPacketLease> _reader;

    /// <summary>
    /// 两条轨道都有数据时的读前包数目标。
    /// </summary>
    private int _readAheadTarget;
    private TimeSpan _targetDuration;
    private int _packetLimit;
    private readonly Action? _onSpace;

    /// <summary>
    /// 有序队列的压缩数据字节预算，为零时不额外限制。
    /// </summary>
    private long _packetBytesLimit;

    /// <summary>
    /// 当前缓存的数据包有效字节数，由同步锁保护。
    /// </summary>
    private long _queuedPacketBytes;

    /// <summary>
    /// 保护共享状态的同步锁。
    /// </summary>
    private readonly object _sync = new();

    /// <summary>
    /// 将原生时间戳换算为秒的时间基。
    /// </summary>
    private double _secondsPerTick;

    private static double SecondsPerTick(AVRational timeBase) => timeBase.num > 0 && timeBase.den > 0
        ? (double)timeBase.num / timeBase.den : 1d / ffmpeg.AV_TIME_BASE;

    /// <summary>
    /// 缺少时间戳时采用的默认单包时长。
    /// </summary>
    private TimeSpan _fallbackPacketDuration;

    /// <summary>
    /// 是否已释放资源。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 是否已关闭写入入口；由同步锁保护。
    /// </summary>
    private bool _completed;

    /// <summary>
    /// 压缩视频丢包后需从关键帧恢复，不能任意覆盖参考包。
    /// </summary>
    private readonly bool _requireKeyFrameAfterOverflow;

    /// <summary>
    /// 当前是否正在等待新的完整关键帧。
    /// </summary>
    private bool _waitingForKeyPacket;

    /// <summary>
    /// 已排队数据包数量。
    /// </summary>
    private int _queuedPacketCount;

    // 高水位后等到低水位才恢复正常预读。另一轨缺包时仍可使用有界的额外容量。
    private bool _atTarget;
    private long _lastRead;
    private long _blockedAt;
    private long _waitedTicks;

    // 独立保护等待统计，避免反压通知锁和队列锁相互嵌套。
    private readonly object _waitGate = new();
    private PacketQueueWaitReason _waitReason;

    public void BeginWait(PacketQueueWaitReason reason)
    {
        lock (_waitGate)
        {
            _blockedAt = Stopwatch.GetTimestamp();
            _waitReason = reason;
        }
    }

    public void EndWait()
    {
        lock (_waitGate)
        {
            _waitedTicks += Stopwatch.GetTimestamp() - _blockedAt;
            _blockedAt = 0;
            _waitReason = PacketQueueWaitReason.None;
        }
    }

    public PacketQueueDiagnosticInfo Snapshot()
    {
        lock (_sync)
        lock (_waitGate)
        {
            var now = Stopwatch.GetTimestamp();
            var current = _blockedAt == 0 ? 0 : now - _blockedAt;
            static TimeSpan Duration(long ticks) => TimeSpan.FromSeconds((double)ticks / Stopwatch.Frequency);
            return new PacketQueueDiagnosticInfo(Count, _queuedPacketBytes, _bufferedDuration,
                _targetDuration == TimeSpan.Zero ? Count >= _readAheadTarget : _atTarget, _completed,
                _lastRead == 0 ? null : Duration(now - _lastRead),
                Duration(current), Duration(_waitedTicks + current)) { WaitReason = _waitReason };
        }
    }

    /// <summary>
    /// 队列当前缓存的媒体时长。
    /// </summary>
    private TimeSpan _bufferedDuration;

    /// <summary>
    /// 初始化 FFmpeg 数据包队列所需的状态和资源。
    /// </summary>
    public FFmpegPacketQueue(int capacity, AVRational timeBase = default, TimeSpan? fallbackPacketDuration = null,
        bool requireKeyFrameAfterOverflow = false, int maxPacketCount = 0, long packetBytesLimit = 0, Action? onSpace = null)
    {
        _readAheadTarget = Math.Max(1, capacity);
        _packetBytesLimit = packetBytesLimit;
        _packetLimit = Math.Max(_readAheadTarget, maxPacketCount);
        _onSpace = onSpace;
        _requireKeyFrameAfterOverflow = requireKeyFrameAfterOverflow;
        _secondsPerTick = SecondsPerTick(timeBase);
        _fallbackPacketDuration = fallbackPacketDuration ?? TimeSpan.FromMilliseconds(33);
        _channel = Channel.CreateBounded<FFmpegPacketLease>(new BoundedChannelOptions(Math.Max(_readAheadTarget, maxPacketCount))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = false,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
        _reader = new TrackingPacketReader(this, _channel.Reader);
    }

    /// <summary>
    /// 供解码线程读取缓存数据包的入口。
    /// </summary>
    public ChannelReader<FFmpegPacketLease> Reader => _reader;

    /// <summary>
    /// 缓冲时长。
    /// </summary>
    public TimeSpan BufferedDuration
    {
        get
        {
            lock (_sync)
            {
                return _bufferedDuration;
            }
        }
    }

    /// <summary>
    /// 当前缓存的数据包数量。
    /// </summary>
    public int Count => Volatile.Read(ref _queuedPacketCount);

    /// <summary>
    /// 实际可消费时长按包持续时间求和，时间戳空洞不能充当缓存。
    /// </summary>
    public bool HasReachedReadAheadTarget(double rate)
    {
        if (_targetDuration == TimeSpan.Zero) return Count >= _readAheadTarget;
        lock (_sync)
        {
            var target = _targetDuration.Ticks * Math.Clamp(rate, 0.5, 4);
            var low = Math.Max(_fallbackPacketDuration.Ticks, target - Math.Max(_fallbackPacketDuration.Ticks, target / 4));
            _atTarget = Count >= 2 && _bufferedDuration.Ticks >= (_atTarget ? low : target);
            return _atTarget;
        }
    }

    // 仅用于本地文件，在发布读包闸门之前配置。目标水位用于普通播放，上限给交错不均的两轨留空间。
    public void ConfigureLocalBudget(bool video, long bitRate)
    {
        var seconds = _fallbackPacketDuration.TotalSeconds;
        if (seconds <= 0 || _packetBytesLimit <= 0) return;
        var target = Math.Ceiling((video ? 0.125 : 0.5) / seconds);
        _readAheadTarget = (int)Math.Clamp(target, _readAheadTarget, Math.Max(_readAheadTarget, video ? 128 : 256));
        _targetDuration = TimeSpan.FromSeconds(_readAheadTarget * seconds);
        _packetLimit = (int)Math.Clamp(Math.Ceiling(4 / seconds), Math.Max(_readAheadTarget, video ? 64 : 128), _packetLimit);
        // 以四秒平均码率加一倍突发余量估算，缺失码率时沿用原保护上限。
        if (bitRate > 0)
            _packetBytesLimit = Math.Clamp(bitRate, video ? 4L << 20 : 512L << 10, _packetBytesLimit);
    }

    /// <summary>
    /// 在开始读取前设置数据包时间基和缺省时长。
    /// </summary>
    public void ConfigureTiming(AVRational timeBase, TimeSpan? fallbackPacketDuration = null)
    {
        lock (_sync)
        {
            _secondsPerTick = SecondsPerTick(timeBase);
            if (fallbackPacketDuration is not null)
            {
                _fallbackPacketDuration = fallbackPacketDuration.Value;
            }
        }
    }

    /// <summary>
    /// 队列已满时丢弃旧包，优先保留最新包。
    /// </summary>
    public bool TryWriteLatest(FFmpegPacketLease packet)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_completed)
            {
                packet.Dispose();
                return false;
            }
            var keyPacket = (packet.Packet->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0;
            if (_requireKeyFrameAfterOverflow)
            {
                if ((packet.Packet->flags & ffmpeg.AV_PKT_FLAG_CORRUPT) != 0)
                {
                    DropBufferedPackets();
                    _waitingForKeyPacket = true;
                    packet.Dispose();
                    return false;
                }
                if (_waitingForKeyPacket && !keyPacket)
                {
                    packet.Dispose();
                    return false;
                }
                _waitingForKeyPacket = false;
            }
            if (_channel.Writer.TryWrite(packet))
            {
                OnPacketEnqueued(packet);
                return true;
            }
            if (_requireKeyFrameAfterOverflow)
            {
                DropBufferedPackets();
                _waitingForKeyPacket = !keyPacket;
                if (keyPacket && _channel.Writer.TryWrite(packet))
                {
                    OnPacketEnqueued(packet);
                    return true;
                }
                packet.Dispose();
                return false;
            }
            if (_channel.Reader.TryRead(out var stale))
            {
                OnPacketDequeued(stale, consumed: false);
                stale.Dispose();
                if (_channel.Writer.TryWrite(packet))
                {
                    OnPacketEnqueued(packet);
                    return true;
                }
            }
            packet.Dispose();
            return false;
        }
    }

    /// <summary>
    /// 尝试按顺序写入，失败时由调用方处理数据包。
    /// </summary>
    public bool TryWriteOrderedWithoutDrop(FFmpegPacketLease packet)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            // 允许空队列接纳一枚超大包，否则无法继续读取。
            if (Count >= _packetLimit) return false;
            if (_packetBytesLimit > 0 && Count > 0 && Math.Max(0, packet.Packet->size) > _packetBytesLimit - _queuedPacketBytes)
                return false;
            if (!_channel.Writer.TryWrite(packet))
                return false;
            OnPacketEnqueued(packet);
            return true;
        }
    }

    /// <summary>
    /// 跳转时归还旧包并重置缓冲时序。
    /// </summary>
    public void Clear()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _waitingForKeyPacket = false;
            _lastRead = 0;
            while (_channel.Reader.TryRead(out var packet))
            {
                packet.Dispose();
            }

            ResetAccounting();
            _onSpace?.Invoke();
        }
    }

    private void DropBufferedPackets()
    {
        while (_channel.Reader.TryRead(out var packet))
        {
            packet.Dispose();
        }
        ResetAccounting();
    }

    /// <summary>
    /// 关闭队列并通知消费者处理结果。
    /// </summary>
    public void Complete(Exception? error = null)
    {
        lock (_sync)
        {
            _completed = true;
            _channel.Writer.TryComplete(error);
        }
    }

    /// <summary>
    /// 释放当前对象持有的资源。
    /// </summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _completed = true;
            _channel.Writer.TryComplete();
            while (_channel.Reader.TryRead(out var packet))
            {
                packet.Dispose();
            }
            ResetAccounting();
        }
    }

    // 由持有队列锁的写入和读取路径调用，时间基只在读包前配置。
    private TimeSpan PacketDuration(FFmpegPacketLease packet)
    {
        var seconds = packet.Packet->duration * _secondsPerTick;
        return seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds / _packetLimit
            ? TimeSpan.FromSeconds(seconds) : _fallbackPacketDuration;
    }

    private void OnPacketEnqueued(FFmpegPacketLease packet)
    {
        _queuedPacketBytes += Math.Max(0, packet.Packet->size);
        _bufferedDuration += PacketDuration(packet);
        Interlocked.Increment(ref _queuedPacketCount);
    }

    private void OnPacketDequeued(FFmpegPacketLease packet, bool consumed = true)
    {
        if (consumed) _lastRead = Stopwatch.GetTimestamp();
        if (Interlocked.Decrement(ref _queuedPacketCount) == 0)
            ResetAccounting();
        else
        {
            _queuedPacketBytes -= Math.Max(0, packet.Packet->size);
            _bufferedDuration -= PacketDuration(packet);
        }
        if (consumed) _onSpace?.Invoke();
    }

    private void ResetAccounting()
    {
        _queuedPacketBytes = 0;
        _bufferedDuration = TimeSpan.Zero;
        _atTarget = false;
        Interlocked.Exchange(ref _queuedPacketCount, 0);
    }

    /// <summary>
    /// 对象已释放时阻止继续操作。
    /// </summary>
    private void ThrowIfDisposed()
    {
        if (_disposed != 0)
        {
            throw new ObjectDisposedException(nameof(FFmpegPacketQueue));
        }
    }
}
