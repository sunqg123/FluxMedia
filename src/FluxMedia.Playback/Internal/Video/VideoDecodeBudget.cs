using FFmpeg.AutoGen;

namespace FluxMedia.Playback.Internal;

/// <summary>播放与索引共用软解并发额度。读包、时钟等待、回调和硬解均不占用额度。</summary>
internal static unsafe class VideoDecodeBudget
{
    // 给音频和 UI 留调度余量。只限制同时执行的原生调用，不限制已打开或暂停的播放器数。
    internal static readonly int Limit = Math.Max(1, Environment.ProcessorCount - 1);
    private static readonly SemaphoreSlim Slots = new(Limit, Limit);

    public static int Send(AVCodecContext* codec, AVPacket* packet)
    {
        if (codec->hw_device_ctx != null) return ffmpeg.avcodec_send_packet(codec, packet);
        Slots.Wait();
        try { return ffmpeg.avcodec_send_packet(codec, packet); }
        finally { Slots.Release(); }
    }

    public static int Receive(AVCodecContext* codec, AVFrame* frame)
    {
        if (codec->hw_device_ctx != null) return ffmpeg.avcodec_receive_frame(codec, frame);
        Slots.Wait();
        try { return ffmpeg.avcodec_receive_frame(codec, frame); }
        finally { Slots.Release(); }
    }
}
