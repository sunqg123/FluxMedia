namespace FluxMedia.Playback.Internal;

/// <summary>各播放器共享的 BGRA 暂存缓冲。只限制空闲内存，外部租约不计入可回收范围。</summary>
internal static class VideoFramePool
{
    // 可容纳三帧 4K BGRA。不同分辨率共用额度，避免在线程池中按每个线程分别滞留大数组。
    internal const int IdleLimit = 96 * 1024 * 1024;
    private const int MaxBuffers = 32;
    private const int Padding = 64;
    private static readonly List<byte[]> Idle = new(MaxBuffers);
    private static int _bytes;
    private static int _generation;

    internal static int IdleBytes { get { lock (Idle) return _bytes; } }

    public static PooledVideoFrameMemoryOwner Rent(int minimumLength)
    {
        if (minimumLength <= 0) throw new ArgumentOutOfRangeException(nameof(minimumLength));
        var length = checked(minimumLength + Padding);
        int generation;
        lock (Idle)
        {
            generation = _generation;
            for (var i = Idle.Count - 1; i >= 0; i--)
            {
                var buffer = Idle[i];
                if (buffer.Length != length) continue;
                Idle.RemoveAt(i);
                _bytes -= buffer.Length;
                return new PooledVideoFrameMemoryOwner(buffer, minimumLength, generation);
            }
        }
        return new PooledVideoFrameMemoryOwner(new byte[length], minimumLength, generation);
    }

    internal static void Return(byte[] buffer, int generation)
    {
        if (buffer.Length > IdleLimit) return;
        lock (Idle)
        {
            if (generation != _generation) return;
            while (Idle.Count >= MaxBuffers || buffer.Length > IdleLimit - _bytes)
            {
                _bytes -= Idle[0].Length;
                Idle.RemoveAt(0);
            }
            Idle.Add(buffer);
            _bytes += buffer.Length;
        }
    }

    public static void Clear()
    {
        lock (Idle)
        {
            _generation++;
            Idle.Clear();
            _bytes = 0;
        }
    }
}
