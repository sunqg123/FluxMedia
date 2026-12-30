using System.Diagnostics;

namespace FluxMedia.Playback.Internal.Audio;

/// <summary>音频线程独占设备调用、写入节奏和可听位置估算。控制方只发布状态并唤醒工作线程。</summary>
internal sealed class AudioRenderer(PlaybackWorkerContext context, IAudioOutputDevice output, AudioPlaybackWorkerCallbacks callbacks)
{
    private readonly AudioPacer _pacer = new();
    private readonly AudioPlaybackTimeline _timeline = new();
    private AudioClockSnapshot _clock = AudioClockSnapshot.Unavailable;
    private AudioBufferPlan _plan;
    private int _sampleRate;
    private int _channels;
    private bool _paused;
    private long _deviceVersion;
    private int _volumeChanged;
    private volatile bool _retired;

    public AudioClockSnapshot Clock => _retired ? AudioClockSnapshot.Unavailable : Volatile.Read(ref _clock);
    public AudioPlaybackTimeline Timeline => _timeline;
    public long Version { get; private set; }
    public bool Available => output.IsAvailable;

    // 只计设备调用本身的耗时。等待数据、暂停、定位和合法的轨道空档不计入。
    private long _deviceCall;
    public bool DeviceStalled
    {
        get
        {
            var start = Volatile.Read(ref _deviceCall);
            return start != 0 && PlaybackClock.ElapsedSince(start).TotalSeconds > 2;
        }
    }

    public void Initialize(int sampleRate, int channels, int frameSize, long version)
    {
        Version = _deviceVersion = version;
        _sampleRate = sampleRate;
        _channels = channels;
        _plan = new AudioBufferPlan(sampleRate, frameSize);
        context.AudioPrerollMs = Math.Min(PlaybackWorkerContext.MaxPrerollMs, _plan.DeviceMs + _plan.WriteAheadMs);
        Volatile.Write(ref _deviceCall, Stopwatch.GetTimestamp());
        try
        {
            output.Initialize(sampleRate, channels, _plan);
            if (_retired) return;
            output.SetVolume(callbacks.Volume(), callbacks.IsMuted());
            if (_retired) return;
            if (!output.IsAvailable)
            {
                context.HasAudioOutput = false;
                context.Timeline.AudioReady(version, TimeSpan.Zero);
                return;
            }
            output.Play();
        }
        finally { Volatile.Write(ref _deviceCall, 0); }
    }

    public void Retire()
    {
        _retired = true;
        context.HasAudioOutput = false;
        context.Timeline.Wake();
    }

    public void Stop()
    {
        context.HasAudioOutput = false;
        if (!_retired) context.Timeline.AudioReady(Version, TimeSpan.Zero);
        Volatile.Write(ref _deviceCall, Stopwatch.GetTimestamp());
        try { output.Stop(); }
        finally
        {
            Volatile.Write(ref _deviceCall, 0);
            UpdateClock(false);
        }
    }

    public void CloseDevice()
    {
        Volatile.Write(ref _deviceCall, Stopwatch.GetTimestamp());
        try { output.Dispose(); }
        finally { Volatile.Write(ref _deviceCall, 0); }
    }

    public void VolumeChanged() => Interlocked.Exchange(ref _volumeChanged, 1);

    public void Synchronize(PlaybackSnapshot state)
    {
        if (_retired || !Available) return;
        var clear = _deviceVersion != state.Version || !state.FrameEpoch.IsCurrent;
        if (!clear && state.IsPaused == _paused && Volatile.Read(ref _volumeChanged) == 0) return;
        Volatile.Write(ref _deviceCall, Stopwatch.GetTimestamp());
        try
        {
            if (clear)
            {
                // 定位开始即作废旧音频。即使合并错过中间状态，版本变化仍会触发清空。
                if (_deviceVersion >= 0) output.Clear();
                if (_retired) return;
                _deviceVersion = state.FrameEpoch.IsCurrent ? state.Version : -1;
                _paused = false;
                UpdateClock(false);
                if (!state.FrameEpoch.IsCurrent) return;
                if (!state.IsPaused) output.Play();
            }
            if (Interlocked.Exchange(ref _volumeChanged, 0) != 0)
                output.SetVolume(callbacks.Volume(), callbacks.IsMuted());
            if (_retired || _paused == state.IsPaused) return;
            _paused = state.IsPaused;
            if (_paused)
            {
                output.Pause();
                UpdateClock(false);
            }
            else output.Play();
        }
        finally { Volatile.Write(ref _deviceCall, 0); }
    }

    public void Reset(long version)
    {
        Version = version;
        _timeline.Reset();
        _pacer.Reset();
        Synchronize(context.Current);
    }

    public void ResetDrift() => _pacer.Reset();

    private bool WaitForOutput(double rate, CancellationToken token,
        out TimeSpan buffered, out TimeSpan delay, out double error)
    {
        var previous = TimeSpan.MaxValue;
        var progress = Stopwatch.GetTimestamp();
        buffered = delay = default;
        error = 0;
        while (!_retired && !token.IsCancellationRequested)
        {
            var state = context.Current;
            if (state.Version != Version || !state.FrameEpoch.IsCurrent) return false;
            Synchronize(state);
            if (state.Phase == PlaybackPhase.InputBlocked)
            {
                context.Timeline.AudioPending(Version, context.IsLive ? _timeline.NextPosition : null);
                continue;
            }
            if (state.IsPaused || !state.Started)
            {
                context.Timeline.Wait(state, token);
                progress = Stopwatch.GetTimestamp();
                continue;
            }

            Volatile.Write(ref _deviceCall, Stopwatch.GetTimestamp());
            try { buffered = output.GetBufferedDuration(out delay); }
            finally { Volatile.Write(ref _deviceCall, 0); }
            if (_retired) return false;
            if (buffered < previous) progress = Stopwatch.GetTimestamp();
            previous = buffered;
            var position = context.Timeline.Read(out var lead);
            var next = _timeline.NextPosition;
            // 设备或进程停顿后，队尾也落在公共时间之前，继续排队只会回放过期声音。
            // 仅丢弃整段已过期的输出，保留解码进度。正常漂移和跨段静音仍按原路径处理。
            if (_timeline.HasWritten && !_timeline.SegmentPending && output.IsPrimed &&
                lead == TimeSpan.Zero && buffered > TimeSpan.Zero && next <= position)
            {
                Volatile.Write(ref _deviceCall, Stopwatch.GetTimestamp());
                try
                {
                    output.Clear();
                    if (_retired) return false;
                    _timeline.DiscardOutput();
                    _pacer.Reset();
                    UpdateClock(false);
                    output.Play();
                }
                finally { Volatile.Write(ref _deviceCall, 0); }
                continue;
            }
            error = (next - position).TotalSeconds / rate - (buffered + delay - lead).TotalSeconds;
            var waitMs = 5;
            if (_timeline.SegmentPending && error > 0.002)
            {
                context.Timeline.AudioReady(Version, TimeSpan.Zero);
                waitMs = (int)Math.Clamp(error * 1000, 1, 20);
            }
            else if (buffered.TotalMilliseconds <= _plan.WriteAheadMs && error * 1000 <= _plan.WriteAheadMs)
                return true;
            if (buffered.TotalMilliseconds > _plan.WriteAheadMs && PlaybackClock.ElapsedSince(progress).TotalSeconds > 2)
                throw new TimeoutException("音频设备持续未消费缓冲。");
            UpdateClock(_timeline.HasWritten && (!_timeline.SegmentPending || buffered > TimeSpan.Zero), buffered, delay);
            context.Timeline.Wait(state, token, waitMs);
        }
        return false;
    }

    public void Write(ReadOnlySpan<byte> pcm, int samples, double rate, long version, CancellationToken token)
    {
        var sync = context.Current;
        if (version != sync.Version || _retired || token.IsCancellationRequested || !sync.FrameEpoch.IsCurrent ||
            samples <= 0 || !Available) return;
        var sampleRate = _sampleRate;
        var outputChannels = _channels;
        var trim = _timeline.TrimLeadingSamples(samples, sampleRate, rate);
        if (trim == samples) return;
        samples -= trim;
        pcm = pcm.Slice(trim * outputChannels * sizeof(short));
        if (!WaitForOutput(rate, token, out var previousBuffer, out var delay, out var error) ||
            _retired || !sync.FrameEpoch.IsCurrent || token.IsCancellationRequested) return;
        var mediaDuration = samples * rate / sampleRate;
        // 超过启动预算或缓冲耗尽后，按实际落后量裁掉过期采样。正常漂移仍由平滑补偿处理。
        var skipped = _pacer.GetLateSamples(error, sampleRate, samples, prefilling: !output.IsPrimed);
        if (skipped > 0)
        {
            _timeline.Skip(skipped * rate / sampleRate);
            if (skipped == samples) return;
            samples -= skipped;
            pcm = pcm.Slice(skipped * outputChannels * sizeof(short));
            mediaDuration = samples * rate / sampleRate;
            error += skipped / (double)sampleRate;
        }
        int written;
        Volatile.Write(ref _deviceCall, Stopwatch.GetTimestamp());
        try
        {
            written = _pacer.Write(output, pcm, samples, outputChannels, error);
            if (!_retired && output.IsPrimed) context.Timeline.AudioReady(version, delay);
        }
        finally { Volatile.Write(ref _deviceCall, 0); }
        if (_retired || !sync.FrameEpoch.IsCurrent) return;
        _timeline.Append(written / (double)sampleRate, rate * samples / written, mediaDuration);
        // 提交 PCM 不改变已经播放的字节数，同一次采样加上新写入量即可发布快照。
        UpdateClock(true, previousBuffer + TimeSpan.FromSeconds(written / (double)sampleRate), delay);
    }

    public void Drain(CancellationToken token)
    {
        var progress = Stopwatch.GetTimestamp();
        var remaining = TimeSpan.MaxValue;
        while (!_retired && !token.IsCancellationRequested && Available)
        {
            var state = context.Current;
            if (state.Version != Version || !state.FrameEpoch.IsCurrent) return;
            Synchronize(state);
            if (state.IsPaused)
            {
                context.Timeline.Wait(state, token);
                progress = Stopwatch.GetTimestamp();
                continue;
            }
            Volatile.Write(ref _deviceCall, Stopwatch.GetTimestamp());
            try
            {
                var left = output.DrainRemaining();
                if (_retired) return;
                context.Timeline.AudioReady(Version, TimeSpan.Zero);
                if (left <= TimeSpan.Zero) return;
                if (left < remaining) progress = Stopwatch.GetTimestamp();
                if (PlaybackClock.ElapsedSince(progress).TotalSeconds > 2)
                    throw new TimeoutException("音频尾部缓冲未排空。");
                remaining = left;
                var buffered = output.GetBufferedDuration(out var delay);
                UpdateClock(true, buffered, delay);
            }
            finally { Volatile.Write(ref _deviceCall, 0); }
            context.Timeline.Wait(state, token, 10);
        }
    }

    /// <summary>
    /// 发布估算的可听位置和设备缓冲，仅供诊断。
    /// </summary>
    private void UpdateClock(bool running, TimeSpan buffered = default, TimeSpan delay = default)
    {
        if (!running)
        {
            Volatile.Write(ref _clock, AudioClockSnapshot.Unavailable);
            return;
        }

        var position = _timeline.GetPosition(buffered + delay, out var rate);
        Volatile.Write(ref _clock, new AudioClockSnapshot
        {
            Version = Version,
            IsRunning = running,
            PresentationTime = position,
            PlaybackRate = rate,
            BufferedDuration = buffered,
            DeviceDelay = delay,
            UpdatedAt = DateTimeOffset.UtcNow
        });
    }
}
