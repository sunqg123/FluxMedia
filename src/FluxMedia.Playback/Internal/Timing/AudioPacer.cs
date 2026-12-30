using FluxMedia.Playback.Internal.Audio;
using System.Buffers;
using System.Runtime.InteropServices;

namespace FluxMedia.Playback.Internal;

/// <summary>以公共时钟校正交错 16 位 PCM 的设备时长。音频测量不回写媒体时钟。</summary>
internal sealed class AudioPacer
{
    private double _filteredError;
    private double _remainder;

    private bool _catchingUp;

    public void Reset()
    {
        _filteredError = _remainder = 0;
        _catchingUp = false;
    }

    // 使用两个阈值，连续跳过多个过期块时不能一跨过大偏差阈值就停止追赶。
    public int GetLateSamples(double error, int sampleRate, int samples, bool prefilling = false)
    {
        // 首批采样尚未交给驱动时没有设备回收抖动，可以更早纠正起播偏差。
        if (error < (prefilling ? -0.040 : -0.100)) _catchingUp = true;
        if (!_catchingUp) return 0;
        var trim = (int)Math.Min(samples, Math.Max(0, -error - 0.010) * sampleRate);
        if (trim < samples) Reset();
        return trim;
    }

    public int Write(IAudioOutputDevice output, ReadOnlySpan<byte> pcm, int samples, int channels, double error)
    {
        // 平滑设备按块回收缓冲产生的抖动。只校正持续偏差，最大调整幅度为 1%。
        _filteredError += (error - _filteredError) * 0.1;
        var correction = Math.Abs(_filteredError) < 0.020 ? 0 : Math.Clamp(_filteredError * 0.1, -0.01, 0.01);
        _remainder += correction * samples;
        var extra = (int)_remainder;
        if (extra == 0 || samples < 3)
        {
            output.Write(pcm);
            return samples;
        }
        _remainder -= extra;
        var count = samples + extra;
        var source = MemoryMarshal.Cast<byte, short>(pcm);
        var buffer = ArrayPool<short>.Shared.Rent(count * channels);
        try
        {
            var target = buffer.AsSpan(0, count * channels);
            for (var i = 0; i < count; i++)
            {
                var position = i * (samples - 1d) / (count - 1);
                var left = Math.Min((int)position, samples - 2);
                var fraction = position - left;
                for (var channel = 0; channel < channels; channel++)
                {
                    var j = left * channels + channel;
                    target[i * channels + channel] = (short)Math.Round(source[j] + (source[j + channels] - source[j]) * fraction);
                }
            }
            output.Write(MemoryMarshal.AsBytes(target));
            return count;
        }
        finally { ArrayPool<short>.Shared.Return(buffer); }
    }
}
