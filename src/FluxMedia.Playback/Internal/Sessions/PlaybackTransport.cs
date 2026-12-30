using FluxMedia.Core.Models;

namespace FluxMedia.Playback.Internal;

/// <summary>由会话持有。所有时间写入和状态快照发布都在同一把锁内完成，不在锁内调用设备或用户代码。</summary>
internal sealed class PlaybackTransport : IPlaybackTimeline
{
    private readonly object _gate = new();
    private readonly PlaybackClock _clock;
    private volatile PlaybackSnapshot _current = new(0, TimeSpan.Zero, new VideoFrameEpoch(), false,
        PlaybackState.Created, PlaybackPhase.Inactive, false, 1);
    private bool _awaitingOutput;
    private bool _seekingPicture;
    private TimeSpan? _lastLivePts;
    private TimeSpan? _videoPosition;
    private long _videoSequence;

    public TimeSpan? VideoPosition { get { lock (_gate) return _videoPosition; } }

    public TimeSpan Position(TimeSpan? duration)
    {
        lock (_gate)
        {
            if (_current.State == PlaybackState.Completed && duration.HasValue) return duration.Value;
            var position = _clock.Position;
            return _current.PlayIntent && duration.HasValue && position > duration.Value ? duration.Value : position;
        }
    }

    public bool UpdateVideo(long version, TimeSpan timestamp, long sequence, VideoFrame? frame = null)
    {
        lock (_gate)
        {
            if (!Accept(version) || (frame is not null && !frame.IsFromEpoch(_current.FrameEpoch))) return false;
            // 隐藏帧可先于在途的显示帧更新位置。按解码顺序裁决，允许暂停时补交同一帧。
            if (_videoPosition.HasValue && sequence < _videoSequence) return false;
            _videoSequence = sequence;
            _videoPosition = timestamp;
            return true;
        }
    }

    public PlaybackTransport(Func<long>? now = null) => _clock = new PlaybackClock(now: now);
    public PlaybackSnapshot Current => _current;

    private void Publish(PlaybackSnapshot state)
    {
        _current = state;
        Monitor.PulseAll(_gate);
    }

    public void Transition(PlaybackState state, bool seekPlays)
    {
        lock (_gate)
        {
            var previous = _current;
            var play = state == PlaybackState.Playing || state == PlaybackState.Seeking && seekPlays;
            var phase = state switch
            {
                PlaybackState.Seeking => PlaybackPhase.Seeking,
                PlaybackState.Playing when previous.Phase == PlaybackPhase.Draining => PlaybackPhase.Draining,
                PlaybackState.Playing => previous.Started ? PlaybackPhase.Running : PlaybackPhase.Preparing,
                PlaybackState.Paused => previous.Started ? PlaybackPhase.Paused : PlaybackPhase.Inactive,
                _ => PlaybackPhase.Inactive
            };
            if (state is PlaybackState.Seeking or PlaybackState.Stopping or PlaybackState.Disposed or PlaybackState.Failed)
                previous.FrameEpoch.Invalidate();
            if (state == PlaybackState.Stopped)
            {
                _videoPosition = null;
                _clock.Start(TimeSpan.Zero, previous.Rate);
            }
            _clock.SetPaused(phase is not (PlaybackPhase.Running or PlaybackPhase.Draining));
            Publish(previous with { State = state, PlayIntent = play, Phase = phase });
        }
    }

    public PlaybackSnapshot Begin(TimeSpan position, bool play, PlaybackSeekFrame? seek = null)
    {
        lock (_gate)
        {
            _current.FrameEpoch.Invalidate();
            _videoPosition = null;
            _lastLivePts = null;
            _awaitingOutput = false;
            var next = new PlaybackSnapshot(_current.Version + 1, position, new VideoFrameEpoch(),
                seek?.Exact == true, _current.State, PlaybackPhase.Preparing, play, _current.Rate);
            _seekingPicture = seek is not null;
            seek?.BindEpoch(next.FrameEpoch);
            _clock.SetPaused(true);
            _clock.Start(position, next.Rate);
            Publish(next);
            return next;
        }
    }

    public void ApplyRate(double rate)
    {
        lock (_gate)
        {
            if (rate == _current.Rate) return;
            _clock.SetRate(rate);
            Publish(_current with { Rate = rate });
        }
    }

    private bool Accept(long version) => version == _current.Version && _current.FrameEpoch.IsCurrent;

    private void Start(TimeSpan position, int prerollMs)
    {
        _awaitingOutput = prerollMs > 0;
        _clock.Start(position, _current.Rate, TimeSpan.FromMilliseconds(prerollMs));
        _clock.SetPaused(!_current.PlayIntent);
        Publish(_current with { Phase = _current.PlayIntent ? PlaybackPhase.Running : PlaybackPhase.Paused });
    }

    public void VideoReady(long version, TimeSpan timestamp, bool live, int prerollMs)
    {
        lock (_gate)
        {
            if (!Accept(version)) return;
            if (_current.Phase is PlaybackPhase.Preparing or PlaybackPhase.InputBlocked)
            {
                // 时间定位保持请求位置，画面可早于或晚于它。精确定位和直播才以帧时间建立锚点。
                // 容器可能把向后定位钳在首个视频关键帧上，连它之前的音频也会被跳过。
                // 保留预览画面，下一次按原始顺序读取，由音频解码器裁到请求时间。
                if (_seekingPicture && !live && !_current.ExactFrame && timestamp > _current.Position)
                    Publish(_current with { PreviewOnly = true, ReadFromOrigin = true, PlayIntent = false });
                var followFrame = live || _current.ExactFrame;
                Start(followFrame ? timestamp : _current.Position, live ? 0 : prerollMs);
            }
            else if (live && _current.PlayIntent && _lastLivePts is { } previous &&
                Math.Abs((timestamp - previous).TotalSeconds) > 1 && Math.Abs((timestamp - _clock.Position).TotalSeconds) > 1)
            {
                // 只接受连续直播源自身的跳变，点播解码迟到或显示停顿不能改变公共时间。
                _clock.Start(timestamp, _current.Rate);
                Monitor.PulseAll(_gate);
            }
            if (live) _lastLivePts = timestamp;
        }
    }

    public bool TryEnterPreview(long version)
    {
        lock (_gate)
        {
            if (!_seekingPicture || !Accept(version) || _current.State != PlaybackState.Seeking ||
                _current.Phase != PlaybackPhase.Preparing) return false;
            if (!_current.PreviewOnly)
                Publish(_current with { PreviewOnly = true, PlayIntent = false });
            return true;
        }
    }

    // 唯一需要提前放行音频的情况是解复用被音频队列阻塞，同时视频解码器正在等待输入。
    public void InputBlocked(long version)
    {
        lock (_gate)
        {
            if (Accept(version) && _current.Phase == PlaybackPhase.Preparing && _current.PlayIntent)
                Publish(_current with { Phase = PlaybackPhase.InputBlocked });
        }
    }

    // 只有已确认的读包反压才能放行音频。直播时间戳可能远离零点，使用首块 PCM 的 PTS。
    public void AudioPending(long version, TimeSpan? liveTimestamp)
    {
        lock (_gate)
        {
            if (Accept(version) && _current.Phase == PlaybackPhase.InputBlocked && _current.PlayIntent)
                Start(liveTimestamp ?? _current.Position, 0);
        }
    }

    public void VideoEnded(long version)
    {
        lock (_gate)
        {
            if (!Accept(version) || !_current.PlayIntent) return;
            if (!_current.Started) Start(_current.Position, 0);
            Publish(_current with { Phase = PlaybackPhase.Draining });
        }
    }

    public void AudioReady(long version, TimeSpan delay)
    {
        lock (_gate)
        {
            if (!_awaitingOutput || !Accept(version)) return;
            _clock.ShortenDelay(delay);
            _awaitingOutput = false;
            Monitor.PulseAll(_gate);
        }
    }

    public TimeSpan Read(out TimeSpan lead)
    {
        lock (_gate)
        {
            var position = _clock.Read(out lead);
            if (_awaitingOutput) lead = TimeSpan.Zero;
            return position;
        }
    }

    public void Wait(PlaybackSnapshot observed, CancellationToken token, int milliseconds = Timeout.Infinite)
    {
        // 工作线程在整个解码循环只注册一次取消唤醒。用快照身份防止状态已更新却错过通知。
        lock (_gate)
            if (ReferenceEquals(observed, _current) && !token.IsCancellationRequested)
                Monitor.Wait(_gate, milliseconds);
    }

    public void Wake()
    {
        // 即使控制项本身不改变播放状态，也要使正在进入等待的旧快照失效。
        lock (_gate) Publish(_current with { });
    }
}
