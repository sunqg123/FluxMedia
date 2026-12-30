
using System.Runtime.InteropServices;

namespace FluxMedia.Playback.Internal.Audio;

/// <summary>
/// Linux 和 macOS 的 OpenAL 流式 PCM 输出。
/// </summary>
internal sealed partial class OpenALPlaybackOutput : IAudioOutputDevice
{
    /// <summary>
    /// 最大已排队缓冲区。
    /// </summary>
    private int _maxQueuedBuffers;
    private readonly Stack<uint> _available = new();
    private double _bytesPerSecond;
    private TimeSpan _fallbackDelay = TimeSpan.FromMilliseconds(40);
    private bool _canReadOffset = true;
    private GetLatency? _getLatency;
    private SetContext? _setThread;
    private GetContext? _getThread;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private unsafe delegate void GetLatency(uint source, int parameter, double* values);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte SetContext(IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetContext();

    /// <summary>
    /// OpenAL 无错误状态。
    /// </summary>
    private const int AlNoError = 0;

    /// <summary>
    /// OpenAL 16 位单声道格式。
    /// </summary>
    private const int AlFormatMono16 = 0x1101;

    /// <summary>
    /// OpenAL 16 位双声道格式。
    /// </summary>
    private const int AlFormatStereo16 = 0x1103;

    /// <summary>
    /// OpenAL 音量参数。
    /// </summary>
    private const int AlGain = 0x100A;

    /// <summary>
    /// OpenAL 音频源状态参数。
    /// </summary>
    private const int AlSourceState = 0x1010;

    /// <summary>
    /// OpenAL 播放中状态。
    /// </summary>
    private const int AlPlaying = 0x1012;

    /// <summary>
    /// OpenAL 已排队缓冲数参数。
    /// </summary>
    private const int AlBuffersQueued = 0x1015;

    /// <summary>
    /// OpenAL 已处理缓冲数参数。
    /// </summary>
    private const int AlBuffersProcessed = 0x1016;

    /// <summary>
    /// 串行化进程共享的 OpenAL 上下文切换及后续操作。
    /// </summary>
    private static readonly object ContextSync = new();

    /// <summary>
    /// 防止同一个实例同时打开和释放设备。
    /// </summary>
    private readonly object _lifetimeSync = new();

    /// <summary>
    /// 实例标识。
    /// </summary>
    private readonly Guid _instanceId;

    /// <summary>
    /// 当前打开的 OpenAL 音频设备句柄。
    /// </summary>
    private IntPtr _device;

    /// <summary>
    /// 当前音频设备的 OpenAL 上下文句柄。
    /// </summary>
    private IntPtr _context;

    /// <summary>
    /// OpenAL 音频源的原生标识。
    /// </summary>
    private uint _source;

    /// <summary>
    /// 当前上传 PCM 数据所采用的音频格式。
    /// </summary>
    private PcmAudioFormat? _format;

    /// <summary>
    /// 当前音频设备中尚未回收的字节数。
    /// </summary>
    private long _queuedBytes;

    /// <summary>
    /// 按音频缓冲区句柄记录的有效字节数。
    /// </summary>
    private readonly Queue<int> _queuedBufferSizes = new();

    /// <summary>
    /// 当前音量，范围为 0 到 1。
    /// </summary>
    private double _volume = 1;

    /// <summary>
    /// 是否静音。
    /// </summary>
    private bool _muted;

    /// <summary>
    /// 是否已释放资源。
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// 当前音频输出的播放状态。
    /// </summary>
    private AudioOutputState _state = AudioOutputState.Created;

    /// <summary>
    /// 初始化 OpenAL 播放输出所需的状态和资源。
    /// </summary>
    public OpenALPlaybackOutput(Guid instanceId)
    {
        _instanceId = instanceId;
    }

    /// <summary>
    /// 是否可用。
    /// </summary>
    public bool IsAvailable => _state is AudioOutputState.Initialized or AudioOutputState.Playing or AudioOutputState.Paused or AudioOutputState.Stopped;

    internal bool UsesLatencyExtension => _getLatency != null;
    internal bool UsesThreadContext => _setThread != null;

    public bool IsPrimed => _state == AudioOutputState.Playing;

    /// <summary>
    /// 后端名称。
    /// </summary>
    public string BackendName => "OpenAL";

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
    /// 打开 OpenAL 设备并创建音频源和缓冲区。
    /// </summary>
    public void Initialize(int sampleRate, int channels, AudioBufferPlan plan)
    {
        lock (_lifetimeSync)
        {
            if (_disposed || IsAvailable)
                return;
            if (sampleRate <= 0)
            {
                Fail($"无效采样率：{sampleRate}");
                return;
            }

            if (channels is not 1 and not 2)
            {
                Fail($"OpenAL 当前仅支持单声道或双声道 PCM，实际声道数：{channels}");
                return;
            }

            try
            {
                _device = OpenALNative.AlcOpenDevice(IntPtr.Zero);
                if (_device == IntPtr.Zero)
                {
                    throw new InvalidOperationException("OpenAL 无法打开默认音频设备。");
                }

                _context = OpenALNative.AlcCreateContext(_device, IntPtr.Zero);
                if (_context == IntPtr.Zero)
                {
                    throw new InvalidOperationException("OpenAL 无法创建音频上下文。");
                }

                _setThread = OpenALNative.Find<SetContext>("ALC_EXT_thread_local_context", "alcSetThreadContext", _device);
                _getThread = OpenALNative.Find<GetContext>("ALC_EXT_thread_local_context", "alcGetThreadContext", _device);
                if (_getThread == null) _setThread = null;
                using (EnterContext())
                {
                    try
                    {
                        _getLatency = OpenALNative.Find<GetLatency>("AL_SOFT_source_latency", "alGetSourcedvSOFT");
                        _maxQueuedBuffers = plan.MaxQueuedBuffers;
                        _bytesPerSecond = sampleRate * (double)channels * sizeof(short);
                        if (_getLatency == null && OpenALNative.IsMacOS)
                            _fallbackDelay = CoreAudioTiming.TryRead() ?? _fallbackDelay;
                        OpenALNative.AlGenSources(1, out _source);
                        ThrowIfAlError("alGenSources");
                        _format = new PcmAudioFormat(sampleRate, channels);
                        ApplyVolume();
                        _state = AudioOutputState.Initialized;
                    }
                    catch
                    {
                        ReleaseSource();
                        throw;
                    }
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _state = AudioOutputState.Failed;
                FluxEngine.Logger.Error(nameof(OpenALPlaybackOutput),
                    $"SessionId={_instanceId} Event=AudioOutputInitFailed Backend={BackendName} SampleRate={sampleRate} Channels={channels} Error={ex.Message}", ex);
                ReleaseNativeResources();
            }
        }
    }

    /// <summary>
    /// 启动或恢复音频输出。
    /// </summary>
    public void Play()
    {
        using (EnterContext())
        {
            if (!PrepareOperation())
                return;
            OpenALNative.AlSourcePlay(_source);
            ThrowIfAlError("alSourcePlay");
            _state = AudioOutputState.Playing;
        }
    }

    /// <summary>
    /// 暂停音频输出。
    /// </summary>
    public void Pause()
    {
        using (EnterContext())
        {
            if (!PrepareOperation())
                return;
            OpenALNative.AlSourcePause(_source);
            ThrowIfAlError("alSourcePause");
            _state = AudioOutputState.Paused;
            Monitor.PulseAll(_lifetimeSync);
        }
    }

    /// <summary>
    /// 停止当前处理并保留必要的清理状态。
    /// </summary>
    public void Stop()
    {
        using (EnterContext())
        {
            if (!PrepareOperation())
                return;
            OpenALNative.AlSourceStop(_source);
            ThrowIfAlError("alSourceStop");
            ClearQueuedBuffers();
            _state = AudioOutputState.Stopped;
        }
    }

    /// <summary>
    /// 清空缓存内容并重置相关状态。
    /// </summary>
    public void Clear()
    {
        using (EnterContext())
        {
            if (!PrepareOperation())
                return;
            OpenALNative.AlSourceStop(_source);
            ThrowIfAlError("alSourceStop");
            ClearQueuedBuffers();
            _state = AudioOutputState.Initialized;
        }
    }

    /// <summary>
    /// 设置音量和静音状态。
    /// </summary>
    public void SetVolume(double volume, bool muted)
    {
        using (EnterContext())
        {
            _volume = Math.Clamp(volume, 0, 1);
            _muted = muted;
            if (PrepareOperation())
            {
                ApplyVolume();
            }
        }
    }

    /// <summary>
    /// 写入数据供后续处理。
    /// </summary>
    public void Write(ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty)
        {
            return;
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            using (EnterContext())
            {
                if (!PrepareOperation() || _format is null)
                    return;
                ReclaimProcessedBuffers();
                if (_queuedBufferSizes.Count < _maxQueuedBuffers)
                {
                    QueuePcmBuffer(pcm);
                    EnsurePlaying();
                    return;
                }
            }
            if (PlaybackClock.ElapsedSince(started).TotalSeconds > 2)
                throw new TimeoutException("等待音频设备写入超时。");
            // 硬件没有回调时，按队首剩余时长等待，暂停和停止可提前唤醒。
            lock (_lifetimeSync)
            {
                if (_disposed || _state == AudioOutputState.Stopped) return;
                if (_queuedBufferSizes.Count > 0)
                    Monitor.Wait(_lifetimeSync, (int)Math.Clamp(_queuedBufferSizes.Peek() * 500 / _bytesPerSecond, 1, 20));
            }
        }
    }

    /// <summary>
    /// 获取设备中尚未播放的音频时长。
    /// </summary>
    public unsafe TimeSpan GetBufferedDuration(out TimeSpan delay)
    {
        using (EnterContext())
        {
            delay = TimeSpan.Zero;
            if (!PrepareOperation()) return TimeSpan.Zero;
            ReclaimProcessedBuffers();
            var remaining = _queuedBytes / _bytesPerSecond;
            if (_state != AudioOutputState.Playing) return TimeSpan.FromSeconds(remaining);

            // 同一快照包含已混音的位置及混音器到输出端的延迟，二者不能重复扣除。
            if (_getLatency != null)
            {
                double* pair = stackalloc double[2];
                _getLatency(_source, 0x1201 /* AL_SEC_OFFSET_LATENCY_SOFT */, pair);
                if (OpenALNative.AlGetError() == AlNoError && pair[0] >= 0 && pair[0] <= remaining + 0.001
                    && pair[1] >= 0 && pair[1] < 5)
                {
                    delay = TimeSpan.FromSeconds(pair[1]);
                    return TimeSpan.FromSeconds(Math.Max(0, remaining - pair[0]));
                }
            }
            delay = _fallbackDelay;
            if (_canReadOffset && _queuedBytes > 0)
            {
                OpenALNative.AlGetSourcei(_source, 0x1026 /* AL_BYTE_OFFSET */, out var bytes);
                _canReadOffset = OpenALNative.AlGetError() == AlNoError;
                if (_canReadOffset && bytes > 0) remaining -= bytes / _bytesPerSecond;
            }
            return TimeSpan.FromSeconds(Math.Max(0, remaining));
        }
    }

    public TimeSpan DrainRemaining() => GetBufferedDuration(out _);

    /// <summary>
    /// 释放当前对象持有的资源。
    /// </summary>
    public void Dispose()
    {
        lock (_lifetimeSync)
        {
            if (_disposed)
                return;
            try
            {
                using (EnterContext())
                {
                    _disposed = true;
                    try
                    {
                        if (_source != 0 && _context != IntPtr.Zero)
                        {
                            OpenALNative.AlSourceStop(_source);
                            ClearQueuedBuffers();
                        }
                    }
                    finally
                    {
                        ReleaseSource();
                    }
                }
            }
            catch (Exception ex)
            {
                FluxEngine.Logger.Error(nameof(OpenALPlaybackOutput),
                    $"SessionId={_instanceId} Event=DisposeAudioError Backend={BackendName} Error={ex.Message}", ex);
            }
            finally
            {
                ReleaseNativeResources();
                _state = AudioOutputState.Disposed;
            }
        }
    }

    /// <summary>
    /// 检查资源是否就绪并切换当前上下文，调用方持有上下文锁。
    /// </summary>
    private bool PrepareOperation()
    {
        if (_disposed || _source == 0 || _context == IntPtr.Zero)
            return false;
        return true;
    }

    // 支持线程上下文时只串行化本实例。旧实现仍需保护进程级的上下文切换和随后的原生调用。
    private ContextScope EnterContext() => new(this);

    private readonly struct ContextScope : IDisposable
    {
        private readonly OpenALPlaybackOutput _owner;
        private readonly IntPtr _previous;
        private readonly bool _shared;

        public ContextScope(OpenALPlaybackOutput owner)
        {
            _owner = owner;
            _previous = IntPtr.Zero;
            Monitor.Enter(owner._lifetimeSync);
            _shared = owner._setThread == null;
            if (_shared) Monitor.Enter(ContextSync);
            try
            {
                if (owner._context == IntPtr.Zero) return;
                if (!_shared) _previous = owner._getThread!();
                if ((_shared ? OpenALNative.AlcMakeContextCurrent(owner._context) : owner._setThread!(owner._context)) == 0)
                    throw new InvalidOperationException("OpenAL 无法在当前线程激活音频上下文。");
            }
            catch
            {
                if (_shared) Monitor.Exit(ContextSync);
                Monitor.Exit(owner._lifetimeSync);
                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                if (!_shared && _owner._context != IntPtr.Zero)
                    _owner._setThread!(_previous);
            }
            finally
            {
                if (_shared) Monitor.Exit(ContextSync);
                Monitor.Exit(_owner._lifetimeSync);
            }
        }
    }

    /// <summary>
    /// 将当前音量和静音设置应用到设备。
    /// </summary>
    private void ApplyVolume()
    {
        OpenALNative.AlSourcef(_source, AlGain, _muted ? 0f : (float)_volume);
        ThrowIfAlError("alSourcef(AL_GAIN)");
    }

    /// <summary>
    /// 上传 PCM 数据并加入音频播放队列。
    /// </summary>
    private unsafe void QueuePcmBuffer(ReadOnlySpan<byte> data)
    {
        var length = data.Length;
        if (!_available.TryPop(out var buffer))
        {
            OpenALNative.AlGenBuffers(1, out buffer);
            ThrowIfAlError("alGenBuffers");
        }

        try
        {
            var format = _format!.Channels == 1 ? AlFormatMono16 : AlFormatStereo16;
            fixed (byte* ptr = data)
                OpenALNative.AlBufferData(buffer, format, (IntPtr)ptr, length, _format.SampleRate);
            ThrowIfAlError("alBufferData");
            OpenALNative.AlSourceQueueBuffers(_source, 1, ref buffer);
            ThrowIfAlError("alSourceQueueBuffers");
            _queuedBufferSizes.Enqueue(length);
            Interlocked.Add(ref _queuedBytes, length);
        }
        catch
        {
            if (buffer != 0)
            {
                OpenALNative.AlDeleteBuffers(1, ref buffer);
            }

            throw;
        }
    }

    /// <summary>
    /// 设备可播放且未暂停时启动音频源。
    /// </summary>
    private void EnsurePlaying()
    {
        OpenALNative.AlGetSourcei(_source, AlSourceState, out var sourceState);
        ThrowIfAlError("alGetSourcei(AL_SOURCE_STATE)");
        if (sourceState == AlPlaying || _state == AudioOutputState.Paused)
            return;
        OpenALNative.AlSourcePlay(_source);
        ThrowIfAlError("alSourcePlay");
        _state = AudioOutputState.Playing;
    }

    /// <summary>
    /// 回收已播放完成的音频缓冲区。
    /// </summary>
    private void ReclaimProcessedBuffers()
    {
        OpenALNative.AlGetSourcei(_source, AlBuffersProcessed, out var processed);
        ThrowIfAlError("alGetSourcei(AL_BUFFERS_PROCESSED)");
        UnqueueBuffers(processed);
    }

    /// <summary>
    /// 回收全部排队缓冲并清零统计。
    /// </summary>
    private void ClearQueuedBuffers()
    {
        OpenALNative.AlGetSourcei(_source, AlBuffersQueued, out var queued);
        ThrowIfAlError("alGetSourcei(AL_BUFFERS_QUEUED)");
        UnqueueBuffers(queued);

        _queuedBufferSizes.Clear();
        Monitor.PulseAll(_lifetimeSync);
        Interlocked.Exchange(ref _queuedBytes, 0);
    }

    /// <summary>
    /// 回收指定数量的缓冲，调用方持有上下文锁。
    /// </summary>
    private void UnqueueBuffers(int count)
    {
        for (var index = 0; index < count; index++)
        {
            OpenALNative.AlSourceUnqueueBuffers(_source, 1, out var buffer);
            ThrowIfAlError("alSourceUnqueueBuffers");
            if (buffer != 0)
            {
                _available.Push(buffer);
            }

            if (_queuedBufferSizes.Count > 0)
            {
                Interlocked.Add(ref _queuedBytes, -_queuedBufferSizes.Dequeue());
            }
        }
    }

    /// <summary>
    /// 释放音源和已回收的缓冲区。
    /// </summary>
    private void ReleaseSource()
    {
        if (_context == IntPtr.Zero)
            return;
        try
        {
            if (_source != 0)
            {
                OpenALNative.AlDeleteSources(1, ref _source);
            }
        }
        finally
        {
            _source = 0;
            while (_available.Count != 0)
            {
                var buffer = _available.Pop();
                OpenALNative.AlDeleteBuffers(1, ref buffer);
            }
            if (_setThread == null) OpenALNative.AlcMakeContextCurrent(IntPtr.Zero);
        }
    }

    /// <summary>
    /// 销毁已解除绑定的上下文并关闭设备，调用方持有实例生命周期锁。
    /// </summary>
    private void ReleaseNativeResources()
    {
        try
        {
            if (_context != IntPtr.Zero)
            {
                var context = _context;
                _context = IntPtr.Zero;
                OpenALNative.AlcDestroyContext(context);
            }
        }
        finally
        {
            if (_device != IntPtr.Zero)
            {
                var device = _device;
                _device = IntPtr.Zero;
                OpenALNative.AlcCloseDevice(device);
            }
        }
    }

    /// <summary>
    /// OpenAL 返回错误时抛出异常。
    /// </summary>
    private void ThrowIfAlError(string operation)
    {
        var error = OpenALNative.AlGetError();
        if (error != AlNoError)
        {
            throw new InvalidOperationException($"OpenAL 调用失败：Operation={operation} ErrorCode=0x{error:X4}");
        }
    }

    /// <summary>
    /// 记录设备错误并更新不可用状态。
    /// </summary>
    private void Fail(string message)
    {
        LastError = message;
        _state = AudioOutputState.Failed;
        FluxEngine.Logger.Error(nameof(OpenALPlaybackOutput),
            $"SessionId={_instanceId} Event=AudioOutputInitFailed Backend={BackendName} Error={message}");
    }
}
