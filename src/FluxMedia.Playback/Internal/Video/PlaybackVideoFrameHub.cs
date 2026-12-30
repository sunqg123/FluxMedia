using FluxMedia.Core.Models;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace FluxMedia.Playback.Internal;

/// <summary>每个枚举器独立持有一份最新帧租约。慢读者只覆盖自己的积压帧。</summary>
internal sealed class PlaybackVideoFrameHub
{
    private readonly object _sync = new();
    private readonly List<Channel<VideoFrameLease>> _readers = new();
    private int _readerCount;
    private bool _ended;

    internal bool HasReaders => Volatile.Read(ref _readerCount) != 0;

    public void Publish(VideoFrame frame, Action<VideoFrame> publish)
    {
        lock (_sync)
        {
            if (_ended || !frame.IsCurrent) return;
            foreach (var output in _readers)
            {
                Drain(output);
                var lease = frame.Retain();
                if (!output.Writer.TryWrite(lease)) lease.Dispose();
            }
        }
        if (frame.IsCurrent) publish(frame);
    }

    private static void Drain(Channel<VideoFrameLease> output)
    {
        while (output.Reader.TryRead(out var previous)) previous.Dispose();
    }

    public void ClearPublicOutput()
    {
        lock (_sync)
            foreach (var reader in _readers) Drain(reader);
    }

    // 新媒体、重播或片尾重新定位。正常播放中的 Seek 保留原有订阅。
    public void BeginOutput()
    {
        lock (_sync) _ended = false;
    }

    // 自然结束时允许读者消费最后一帧，停止和失败则直接丢弃。
    public void ResetPublicOutput(bool drainLast = false)
    {
        lock (_sync)
        {
            _ended = true;
            foreach (var reader in _readers)
            {
                reader.Writer.TryComplete();
                if (!drainLast) Drain(reader);
            }
            _readers.Clear();
            Volatile.Write(ref _readerCount, 0);
        }
    }

    public async IAsyncEnumerable<VideoFrame> ReadVideoFramesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Channel<VideoFrameLease> output;
        lock (_sync)
        {
            if (_ended) yield break;
            output = Channel.CreateBounded<VideoFrameLease>(new BoundedChannelOptions(1)
            {
                // 写端也会移走尚未被消费的旧帧。
                SingleReader = false,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait
            });
            _readers.Add(output);
            Volatile.Write(ref _readerCount, _readers.Count);
        }

        try
        {
            await foreach (var lease in output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                using (lease)
                    if (lease.Frame.IsCurrent) yield return lease.Frame;
            }
        }
        finally
        {
            lock (_sync)
            {
                _readers.Remove(output);
                Volatile.Write(ref _readerCount, _readers.Count);
                output.Writer.TryComplete();
                Drain(output);
            }
        }
    }
}
