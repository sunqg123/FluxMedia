using FluxMedia.Core.Models;

namespace FluxMedia.Playback.Internal;

/// <summary>单槽交付。解码不等待订阅者，交付不依赖线程池空闲。</summary>
internal sealed class PlaybackFramePump(PlaybackVideoFrameHub output, Action<VideoFrame> publish,
    Action<long> notifyProgress, Action<VideoFrame>? acceptPendingSeek = null) : IDisposable
{
    private readonly object _gate = new();
    private VideoFrame? _pending;
    private long? _progress;
    private bool _completed;
    private bool _dispatching;

    public void NotifyProgress(long version)
    {
        lock (_gate)
        {
            if (_completed || _pending is not null) return;
            _progress = version;
            Monitor.Pulse(_gate);
        }
    }

    public void Queue(VideoFrame frame)
    {
        VideoFrame? release = frame;
        lock (_gate)
        {
            if (!_completed && frame.IsCurrent)
            {
                release = _pending;
                _pending = frame;
                _progress = null;
                if (_dispatching) acceptPendingSeek?.Invoke(frame);
                Monitor.Pulse(_gate);
            }
        }
        release?.Dispose();
    }

    // 正常结束保留末帧，取消则直接归还未交付帧。
    public void Complete()
    {
        lock (_gate)
        {
            _completed = true;
            Monitor.Pulse(_gate);
        }
    }

    public Task RunAsync(CancellationToken token) => PlaybackWorkers.Start(() => Run(token));

    private void Run(CancellationToken token)
    {
        using var registration = token.Register(Dispose);
        try
        {
            while (true)
            {
                VideoFrame? frame;
                long? progress;
                lock (_gate)
                {
                    _dispatching = false;
                    while (_pending is null && _progress is null && !_completed)
                        Monitor.Wait(_gate);
                    frame = _pending;
                    progress = _progress;
                    if (frame is null && progress is null) return;
                    _dispatching = true;
                    _pending = null;
                    _progress = null;
                }

                using (frame)
                {
                    if (token.IsCancellationRequested) return;
                    if (frame is { IsCurrent: true }) output.Publish(frame, publish);
                    else if (progress.HasValue) notifyProgress(progress.Value);
                }
            }
        }
        finally { Dispose(); }
    }

    public void Dispose()
    {
        VideoFrame? release;
        lock (_gate)
        {
            _completed = true;
            release = _pending;
            _pending = null;
            _progress = null;
            Monitor.Pulse(_gate);
        }
        release?.Dispose();
    }
}
