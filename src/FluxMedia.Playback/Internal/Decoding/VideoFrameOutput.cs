using FFmpeg.AutoGen;
using FluxMedia.Core.Models;
using FluxMedia.Playback.Internal.Hardware;
using CorePixelFormat = FluxMedia.Core.Models.PixelFormat;

namespace FluxMedia.Playback.Internal;

/// <summary>解码线程独占的像素转换和输出资源。隐藏画面只保留最新原生帧，直到暂停或结束。</summary>
internal sealed unsafe class VideoFrameOutput(PlaybackWorkerContext context, VideoPlaybackWorkerCallbacks callbacks,
    PlaybackOptions options, VideoFrameEpoch producer, D3D11HardwareVideoContext? d3d11Hardware,
    VaapiHardwareVideoContext? vaapiHardware, double fps, int initialWidth, int initialHeight,
    Action<int, string> checkDecoderResult) : IDisposable
{
    private AVFrame* _download;
    private AVFrame* _pending;
    private VideoFrameEpoch? _pendingEpoch;
    private TimeSpan _pendingTime;
    private long _pendingSequence;
    private SwsContext* _scale;
    private AVPixelFormat _pixelFormat = AVPixelFormat.AV_PIX_FMT_NONE;
    private int _width = Math.Max(1, initialWidth);
    private int _height = Math.Max(1, initialHeight);
    private VideoFormat? _outputFormat;
    private long _retryGpuAfter;

    private VideoFormat GetOutputFormat(int width, int height, double frameRate)
    {
        var effectiveRate = frameRate > 0 ? frameRate : 25;
        if (_outputFormat is not { } current || current.Width != width || current.Height != height || current.FramesPerSecond != effectiveRate)
            _outputFormat = new VideoFormat(width, height, effectiveRate, CorePixelFormat.Bgra32);
        return _outputFormat;
    }

    public bool ShowOrDefer(AVFrame* picture, TimeSpan timestamp, long sequence, PlaybackSnapshot state)
    {
        DiscardPending();
        if (state.FrameEpoch.IsVideoReady && !callbacks.NeedsFrame())
        {
            if (_pending == null) _pending = ffmpeg.av_frame_alloc();
            if (_pending == null) throw new OutOfMemoryException();
            ffmpeg.av_frame_move_ref(_pending, picture);
            _pendingEpoch = state.FrameEpoch;
            _pendingTime = timestamp;
            _pendingSequence = sequence;
            callbacks.AdvancePosition(timestamp, state.Version, sequence);
            return false;
        }

        ConvertAndPublish(picture, timestamp, sequence, state.FrameEpoch);
        return true;
    }

    public void Flush()
    {
        if (_pendingEpoch is { IsCurrent: true } epoch && producer.IsCurrent)
            ConvertAndPublish(_pending, _pendingTime, _pendingSequence, epoch);
        DiscardPending();
    }

    public void DiscardPending()
    {
        if (_pendingEpoch == null) return;
        ffmpeg.av_frame_unref(_pending);
        _pendingEpoch = null;
    }

    private void ConvertAndPublish(AVFrame* frame, TimeSpan timestamp, long publishedSequence, VideoFrameEpoch epoch)
    {
        VideoFrame? frameToPublish = null;
        var presentationFrame = frame;
        var isD3D11Frame = d3d11Hardware is not null && (AVPixelFormat)frame->format == AVPixelFormat.AV_PIX_FMT_D3D11;
        var isVaapiFrame = vaapiHardware?.IsHardwareFrame(frame) == true;
        if ((isD3D11Frame && !callbacks.VideoCapabilities().SupportsD3D11SharedTexture) || isVaapiFrame)
        {
            presentationFrame = DownloadHardwareFrame(frame, ref _download);
        }

        if (d3d11Hardware is not null && presentationFrame == frame && (AVPixelFormat)frame->format == AVPixelFormat.AV_PIX_FMT_D3D11)
        {
            frameToPublish = TryConvertD3D11Frame(d3d11Hardware, frame, fps, timestamp, publishedSequence);
            if (frameToPublish is null)
            {
                presentationFrame = DownloadHardwareFrame(frame, ref _download);
            }
        }

        if (frameToPublish is null)
        {
            EnsureScaleContext(presentationFrame, ref _width, ref _height, ref _pixelFormat, ref _scale);
            frameToPublish = CreateBgraFrame(presentationFrame, _scale, _width, _height, fps, timestamp, publishedSequence);
        }

        try
        {
            frameToPublish.BindEpoch(epoch, producer);
            callbacks.FrameReady(frameToPublish);
            frameToPublish = null;
            if (!epoch.IsVideoReady) epoch.MarkVideoReady();
        }
        finally
        {
            frameToPublish?.Dispose();
            if (_download != null) ffmpeg.av_frame_unref(_download);
        }
    }

    /// <summary>
    /// 复用下载目标，将硬件帧复制到系统内存。
    /// </summary>
    private AVFrame* DownloadHardwareFrame(AVFrame* frame, ref AVFrame* softwareFrame)
    {
        if (softwareFrame == null)
        {
            softwareFrame = ffmpeg.av_frame_alloc();
        }
        if (softwareFrame == null)
        {
            throw new InvalidOperationException("FFmpeg failed to allocate a hardware-frame download target.");
        }

        ffmpeg.av_frame_unref(softwareFrame);
        checkDecoderResult(ffmpeg.av_hwframe_transfer_data(softwareFrame, frame, 0), "av_hwframe_transfer_data");
        return softwareFrame;
    }

    /// <summary>
    /// 尝试创建共享纹理帧，自动模式失败时交回 CPU 路径。
    /// </summary>
    private VideoFrame? TryConvertD3D11Frame(D3D11HardwareVideoContext d3d11Hardware, AVFrame* frame,
        double frameRate, TimeSpan timestamp, long publishedSequence)
    {
        try
        {
            if (System.Diagnostics.Stopwatch.GetTimestamp() < _retryGpuAfter) return null;
            return d3d11Hardware.ConvertFrame(frame, GetOutputFormat(frame->width, frame->height, frameRate), timestamp, publishedSequence);
        }
        catch (Exception ex) when (options.VideoAcceleration == VideoAccelerationMode.Auto)
        {
            // 设备或格式临时不可用时继续走下载路径，避免每一帧都重新创建失败的视图。
            _retryGpuAfter = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency;
            FluxEngine.Logger.Warning(nameof(VideoFrameOutput),
                $"SessionId={context.InstanceId} Event=GpuConversionFallback Error={ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 转换为 BGRA 帧，转换失败时归还缓冲。
    /// </summary>
    private VideoFrame CreateBgraFrame(AVFrame* presentationFrame, SwsContext* swsContext,
        int width, int height, double frameRate, TimeSpan timestamp, long publishedSequence)
    {
        var destinationStride = checked(width * 4);
        var frameLength = checked(height * destinationStride);
        var frameOwner = VideoFramePool.Rent(frameLength);
        try
        {
            fixed (byte* target = frameOwner.Memory.Span)
            {
                byte_ptrArray4 destinationData = default;
                int_array4 destinationLinesize = default;
                destinationData[0] = target;
                destinationLinesize[0] = destinationStride;
                var scaledRows = ffmpeg.sws_scale(swsContext, presentationFrame->data, presentationFrame->linesize, 0, height, destinationData, destinationLinesize);
                if (scaledRows != height)
                {
                    throw new InvalidOperationException($"Video pixel conversion returned {scaledRows} rows; expected {height}.");
                }
            }
        }
        catch
        {
            frameOwner.Release();
            throw;
        }

        return new VideoFrame(GetOutputFormat(width, height, frameRate), frameOwner, frameLength, timestamp, publishedSequence, destinationStride);
    }

    /// <summary>
    /// 按当前像素格式创建或更新缩放上下文。
    /// </summary>
    private static void EnsureScaleContext(AVFrame* frame, ref int width, ref int height, ref AVPixelFormat sourcePixelFormat, ref SwsContext* swsContext)
    {
        if (frame->format < 0)
        {
            throw new InvalidOperationException("Decoded video frame has an invalid pixel format.");
        }

        var frameWidth = frame->width > 0 ? frame->width : width;
        var frameHeight = frame->height > 0 ? frame->height : height;
        var framePixelFormat = (AVPixelFormat)frame->format;
        if (swsContext != null && frameWidth == width && frameHeight == height && framePixelFormat == sourcePixelFormat)
        {
            return;
        }

        if (swsContext != null)
        {
            ffmpeg.sws_freeContext(swsContext);
            swsContext = null;
        }

        width = frameWidth;
        height = frameHeight;
        sourcePixelFormat = framePixelFormat;
        swsContext = ffmpeg.sws_getContext(width, height, sourcePixelFormat, width, height, AVPixelFormat.AV_PIX_FMT_BGRA, (int)SwsFlags.SWS_BILINEAR, null, null, null);
        if (swsContext == null)
        {
            throw new InvalidOperationException("Video pixel format conversion context creation failed.");
        }
    }

    public void Dispose()
    {
        var pending = _pending;
        var download = _download;
        _pending = _download = null;
        if (pending != null) ffmpeg.av_frame_free(&pending);
        if (download != null) ffmpeg.av_frame_free(&download);
        if (_scale != null) ffmpeg.sws_freeContext(_scale);
        _scale = null;
    }
}
