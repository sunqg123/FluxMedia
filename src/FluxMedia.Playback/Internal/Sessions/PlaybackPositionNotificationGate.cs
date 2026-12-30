using System.Diagnostics;

namespace FluxMedia.Playback.Internal;

/// <summary>只为有订阅的播放创建通知定时器。它唤醒帧泵，不推进媒体时钟。</summary>
internal sealed class PlaybackPositionNotificationGate(Func<bool> enabled, Action request) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    private readonly object _sync = new();
    private Timer? _timer;
    private bool _disposed;
    private long? _last;

    public void UpdateSubscription()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (enabled()) _timer ??= new Timer(_ => request(), null, Interval, Interval);
            else
            {
                _timer?.Dispose();
                _timer = null;
            }
        }
    }

    // 仅当前帧泵写入；切源等待旧帧泵退出后才重置。
    public bool ShouldPublish()
    {
        if (_last.HasValue && PlaybackClock.ElapsedSince(_last.Value) < Interval) return false;
        _last = Stopwatch.GetTimestamp();
        return true;
    }

    public void Reset() => _last = null;

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
