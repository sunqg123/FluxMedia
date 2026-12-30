namespace FluxMedia.Playback.Internal.Audio;

/// <summary>按解码块大小对齐缓冲预算。配置在打开音轨时计算，设备实时位置另行采样。</summary>
internal readonly struct AudioBufferPlan
{
    public readonly int DeviceMs;
    public readonly int WriteAheadMs;
    public readonly int MaxQueuedBuffers;
    public readonly int CapacityMs;

    public AudioBufferPlan(int sampleRate, int frameSamples)
    {
        var blockMs = frameSamples > 0 && sampleRate > 0
            ? Math.Clamp(1000d * frameSamples / sampleRate, 1, 100) : 20;
        // 两个 WaveOut 缓冲区各容纳完整解码块，限制启动开销。
        DeviceMs = 2 * (int)Math.Clamp(Math.Ceiling(Math.Round(50 / blockMs) * blockMs), 40, 60);
        WriteAheadMs = DeviceMs + (int)Math.Ceiling(2 * blockMs);
        MaxQueuedBuffers = (int)Math.Clamp(Math.Ceiling(WriteAheadMs / blockMs) + 2, 8, 64);
        CapacityMs = Math.Max(WriteAheadMs + DeviceMs, 500);
    }
}
