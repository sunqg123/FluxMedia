using NAudio;
using NAudio.Wave;

namespace FluxMedia.Playback.Internal.Audio;

/// <summary>
/// Windows NAudio 输出实现。
/// </summary>
internal sealed class NAudioPlaybackOutput : IAudioOutputDevice
{
    /// <summary>
    /// 实例标识。
    /// </summary>
    private readonly Guid _instanceId;

    // WinMM 在缓冲区归还时触发事件。等待由系统复用，播放期间不占住线程池工作线程。
    private IntPtr _device;
    private AutoResetEvent? _returned;
    private RegisteredWaitHandle? _registration;
    private readonly WaveOutBuffer?[] _blocks = new WaveOutBuffer?[2];
    private volatile bool _primed;

    /// <summary>
    /// 供播放设备读取的 PCM 音频缓冲。
    /// </summary>
    private BufferedWaveProvider? _buffer;
    private OutputQueue? _queue;
    private readonly object _control = new();

    // WaveOut 每次取一整块数据。记录实际提交量和最后一个有效采样，区分补零与尾音。
    private sealed class OutputQueue(BufferedWaveProvider source, int capacity) : IWaveProvider
    {
        private long _submitted;
        private long _audioEnd;
        public WaveFormat WaveFormat => source.WaveFormat;

        public void Reset() => _submitted = _audioEnd = 0;

        public int Read(byte[] buffer, int offset, int count)
        {
            lock (this)
            {
                var read = source.Read(buffer, offset, count);
                if (read > 0) _audioEnd = _submitted + read;
                if (read < count) Array.Clear(buffer, offset + read, count - read);
                _submitted += count;
                Monitor.Pulse(this);
                return count;
            }
        }

        public void WaitForSpace(int bytes)
        {
            lock (this)
                if (source.BufferLength - source.BufferedBytes < bytes)
                    Monitor.Wait(this, 50);
        }

        public TimeSpan Measure(IntPtr device, object control, bool primed, bool draining, out TimeSpan delay)
        {
            // GetPosition 可能持有驱动锁，不能在回调锁内调用。
            if (!primed)
            {
                delay = TimeSpan.Zero;
                return source.BufferedDuration;
            }
            long? played;
            try { played = WaveOutUtils.GetPositionBytes(device, control); }
            catch (Exception ex) when (ex is NAudio.MmException or NotSupportedException) { played = null; }
            lock (this)
            {
                var bytesPerSecond = WaveFormat.AverageBytesPerSecond;
                var buffered = source.BufferedBytes;
                var end = draining && buffered == 0 ? _audioEnd : _submitted;
                // WinMM 字节计数器为 32 位，按差值处理长时间播放时的回绕。
                var pending = played.HasValue
                    ? Math.Clamp(unchecked((int)(end - played.Value)), 0, capacity)
                    : Math.Clamp(capacity - (_submitted - end), 0, Math.Min(capacity, end));
                delay = TimeSpan.FromSeconds(pending / (double)bytesPerSecond);
                return TimeSpan.FromSeconds(buffered / (double)bytesPerSecond);
            }
        }
    }

    /// <summary>
    /// 首批设备缓冲的字节数。
    /// </summary>
    private int _prefillBytes;
    // 只有音频工作器写入，BufferedWaveProvider 会同步复制数据。
    private byte[] _scratch = Array.Empty<byte>();

    /// <summary>
    /// 状态。
    /// </summary>
    private volatile AudioOutputState _state = AudioOutputState.Created;

    /// <summary>
    /// 初始化 NAudio 播放输出所需的状态和资源。
    /// </summary>
    public NAudioPlaybackOutput(Guid instanceId)
    {
        _instanceId = instanceId;
    }

    /// <summary>
    /// 是否可用。
    /// </summary>
    public bool IsAvailable => _state is AudioOutputState.Initialized or AudioOutputState.Playing or AudioOutputState.Paused or AudioOutputState.Stopped;

    public bool IsPrimed => _primed && _state == AudioOutputState.Playing;

    /// <summary>
    /// 后端名称。
    /// </summary>
    public string BackendName => "NAudio.WinMM";

    /// <summary>
    /// 最近错误。
    /// </summary>
    public string? LastError
    {
        get; private set;
    }

    /// <summary>
    /// 当前运行状态。
    /// </summary>
    public AudioOutputState State => _state;

    /// <summary>
    /// 按 PCM 格式创建 Windows 音频播放设备。
    /// </summary>
    public void Initialize(int sampleRate, int channels, AudioBufferPlan plan)
    {
        if (IsAvailable)
            return;
        try
        {
            var waveFormat = new WaveFormat(sampleRate, 16, channels);
            _buffer = new BufferedWaveProvider(waveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(plan.CapacityMs),
                DiscardOnBufferOverflow = false,
                ReadFully = false
            };
            var blockBytes = waveFormat.ConvertLatencyToByteSize(plan.DeviceMs / _blocks.Length);
            _prefillBytes = _blocks.Length * blockBytes;
            _queue = new OutputQueue(_buffer, _prefillBytes);
            _returned = new AutoResetEvent(false);
            MmException.Try(WaveInterop.waveOutOpenWindow(out _device, new IntPtr(-1), waveFormat,
                _returned.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero,
                WaveInterop.WaveInOutOpenFlags.CallbackEvent), "waveOutOpen");
            for (var i = 0; i < _blocks.Length; i++)
                _blocks[i] = new WaveOutBuffer(_device, blockBytes, _queue, _control);
            _registration = ThreadPool.RegisterWaitForSingleObject(_returned,
                static (self, _) => ((NAudioPlaybackOutput)self!).OnBuffersReturned(), this, Timeout.Infinite, false);
            _state = AudioOutputState.Initialized;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _state = AudioOutputState.Failed;
            FluxEngine.Logger.Error(nameof(NAudioPlaybackOutput),
                $"SessionId={_instanceId} Event=AudioOutputInitFailed Backend={BackendName} SampleRate={sampleRate} Channels={channels} Error={ex.Message}", ex);
            Dispose();
        }
    }

    /// <summary>
    /// 启动或恢复音频输出。
    /// </summary>
    public void Play()
    {
        lock (_control)
        {
            if (!IsAvailable || _state == AudioOutputState.Stopped) return;
            var resume = _state == AudioOutputState.Paused && _primed;
            _state = AudioOutputState.Playing;
            if (resume)
            {
                MmException.Try(WaveInterop.waveOutRestart(_device), "waveOutRestart");
                Refill();
            }
            else StartIfReady();
        }
    }

    private void StartIfReady(bool draining = false)
    {
        if (_primed) return;
        lock (_control)
        {
            if (_primed || _state != AudioOutputState.Playing || _buffer is null ||
                _buffer.BufferedBytes < (draining ? 1 : _prefillBytes)) return;
            _queue!.Reset();
            _primed = true;
            Refill();
        }
    }

    private void OnBuffersReturned()
    {
        Exception failure;
        lock (_control)
        {
            // Reset 和关闭后仍可能有旧通知在排队。只处理当前设备已归还的块。
            if (!IsPrimed) return;
            try { Refill(); return; }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _state = AudioOutputState.Failed;
                failure = ex;
            }
        }
        FluxEngine.Logger.Error(nameof(NAudioPlaybackOutput),
            $"SessionId={_instanceId} Event=AudioOutputPlaybackStoppedUnexpectedly Backend={BackendName}", failure);
    }

    private void Refill()
    {
        foreach (var block in _blocks)
            if (block is { InQueue: false }) block.OnDone();
    }

    private void ResetDevice()
    {
        if (!_primed) return;
        MmException.Try(WaveInterop.waveOutReset(_device), "waveOutReset");
        _primed = false;
    }

    /// <summary>
    /// 暂停音频输出。
    /// </summary>
    public void Pause()
    {
        lock (_control)
        {
            if (!IsAvailable || _state == AudioOutputState.Stopped) return;
            if (_primed) MmException.Try(WaveInterop.waveOutPause(_device), "waveOutPause");
            _state = AudioOutputState.Paused;
        }
    }

    /// <summary>
    /// 停止当前处理并保留必要的清理状态。
    /// </summary>
    public void Stop()
    {
        lock (_control)
        {
            ResetDevice();
            if (IsAvailable) _state = AudioOutputState.Stopped;
        }
    }

    /// <summary>
    /// 清空缓存内容并重置相关状态。
    /// </summary>
    public void Clear()
    {
        lock (_control)
        {
            // Seek 既要丢弃软件缓存，也要撤销已交给 WaveOut 的旧位置采样。
            ResetDevice();
            _buffer?.ClearBuffer();
        }
    }

    /// <summary>
    /// 设置音量和静音状态。
    /// </summary>
    public void SetVolume(double volume, bool muted)
    {
        var actualVolume = Math.Clamp(volume, 0, 1);
        lock (_control)
            if (_device != IntPtr.Zero)
                WaveOutUtils.SetWaveOutVolume(muted ? 0f : (float)actualVolume, _device, _control);
    }

    // WinMM 已归还音频块时，注册等待的线程池回调可能尚未执行。复用正在读取设备水位的
    // 音频线程补交已归还的块。与回调共用设备锁和 InQueue 检查，不能重复投递。
    private void ServiceReturnedBuffers()
    {
        if (!IsPrimed) return;
        lock (_control)
        {
            if (IsPrimed && _buffer is { BufferedBytes: > 0 }) Refill();
        }
    }

    /// <summary>
    /// 获取设备中尚未播放的音频时长。
    /// </summary>
    public TimeSpan GetBufferedDuration(out TimeSpan delay)
    {
        ServiceReturnedBuffers();
        delay = TimeSpan.Zero;
        return _queue?.Measure(_device, _control, _primed, false, out delay) ?? TimeSpan.Zero;
    }

    public TimeSpan DrainRemaining()
    {
        StartIfReady(draining: true);
        ServiceReturnedBuffers();
        if (_queue is not { } queue) return TimeSpan.Zero;
        var buffered = queue.Measure(_device, _control, _primed, true, out var delay);
        return buffered + delay;
    }

    /// <summary>
    /// 写入数据供后续处理。
    /// </summary>
    public void Write(ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty)
            return;
        if (_scratch.Length < pcm.Length) _scratch = new byte[pcm.Length];
        pcm.CopyTo(_scratch);
        Write(_scratch, pcm.Length);
    }

    /// <summary>
    /// 写入数据供后续处理。
    /// </summary>
    private void Write(byte[] data, int length)
    {
        var buffer = _buffer;
        if (buffer is null || length <= 0)
            return;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_state is AudioOutputState.Initialized or AudioOutputState.Playing or AudioOutputState.Paused)
        {
            if (buffer.BufferLength - buffer.BufferedBytes >= length)
            {
                buffer.AddSamples(data, 0, length);
                StartIfReady();
                return;
            }
            if (PlaybackClock.ElapsedSince(started).TotalSeconds > 2)
                throw new TimeoutException("等待音频设备写入超时。");
            _queue?.WaitForSpace(length);
        }
        // Stop / Dispose 时立即结束等待，避免音频缓冲阻塞播放器退出。
        return;
    }

    /// <summary>
    /// 释放当前对象持有的资源。
    /// </summary>
    public void Dispose()
    {
        lock (_control)
        {
            _state = AudioOutputState.Disposed;
            _registration?.Unregister(null);
            _registration = null;
            if (_device != IntPtr.Zero)
            {
                WaveInterop.waveOutReset(_device);
                _primed = false;
                for (var i = 0; i < _blocks.Length; i++)
                {
                    _blocks[i]?.Dispose();
                    _blocks[i] = null;
                }
                WaveInterop.waveOutClose(_device);
                _device = IntPtr.Zero;
            }
            _returned?.Dispose();
            _returned = null;
            _buffer = null;
            _queue = null;
            _scratch = Array.Empty<byte>();
        }
    }
}
