using System.Diagnostics;

namespace FluxMedia.Playback.Internal.Audio;

/// <summary>每个播放器最多保留一个尚未返回的音频设备调用。后续管线可独立运行视频。</summary>
internal sealed class PlaybackAudioLifetime
{
    private readonly Func<Guid, IAudioOutputDevice> _create;
    private long _retiredAt;
    private static int _pending;

    internal PlaybackAudioLifetime(Func<Guid, IAudioOutputDevice>? create = null)
        => _create = create ?? AudioOutputDeviceFactory.Create;

    internal static int PendingCount => Volatile.Read(ref _pending);
    internal TimeSpan? RetiredFor
    {
        get
        {
            var start = Volatile.Read(ref _retiredAt);
            return start == 0 ? null : PlaybackClock.ElapsedSince(start);
        }
    }

    internal IAudioOutputDevice? Create(Guid id) =>
        Volatile.Read(ref _retiredAt) == 0 ? _create(id) : null;

    internal void Track(Task worker, Guid id)
    {
        Volatile.Write(ref _retiredAt, Stopwatch.GetTimestamp());
        Interlocked.Increment(ref _pending);
        _ = ObserveAsync(worker, id);
    }

    private async Task ObserveAsync(Task worker, Guid id)
    {
        try { await worker.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            FluxEngine.Logger.Error(nameof(PlaybackAudioLifetime), $"SessionId={id} Event=RetiredAudioCleanup", error);
        }
        finally
        {
            Volatile.Write(ref _retiredAt, 0);
            Interlocked.Decrement(ref _pending);
        }
    }
}
