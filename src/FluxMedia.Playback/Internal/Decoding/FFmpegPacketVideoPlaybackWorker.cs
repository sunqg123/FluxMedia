using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using FluxMedia.Core.Models;
using FluxMedia.FFmpeg.Extensions;
using FluxMedia.FFmpeg.Native;
using FluxMedia.FFmpeg.Pipeline;
using FluxMedia.Playback.Internal.Hardware;

namespace FluxMedia.Playback.Internal;

/// <summary>
/// 消费视频包并解码、调度和输出视频帧。
/// </summary>
internal sealed unsafe class FFmpegPacketVideoPlaybackWorker : IDisposable
{
    /// <summary>
    /// 本代媒体信息和实时控制入口。
    /// </summary>
    private readonly PlaybackWorkerContext _context;

    /// <summary>
    /// 当前流的数据包输入。
    /// </summary>
    private readonly FFmpegPacketInput _input;

    /// <summary>
    /// 本工作器的控制与输出回调。
    /// </summary>
    private readonly VideoPlaybackWorkerCallbacks _callbacks;

    /// <summary>
    /// 配置。
    /// </summary>
    private readonly PlaybackOptions _options;

    /// <summary>
    /// 是否已释放资源。
    /// </summary>
    private volatile bool _disposed;
    private bool _hardwareActive;
    public bool HardwareFailed { get; private set; }

    private void CheckDecoderResult(int result, string stage)
    {
        if (result < 0 && _hardwareActive && _options.VideoAcceleration == VideoAccelerationMode.Auto)
            HardwareFailed = true;
        FFmpegErrorHelper.ThrowIfError(result, stage);
    }

    /// <summary>
    /// 退役时失效，阻止旧管线的帧继续显示。
    /// </summary>
    private readonly VideoFrameEpoch _producerEpoch = new();

    /// <summary>
    /// 当前解码状态对应的跳转帧代次。
    /// </summary>
    private VideoFrameEpoch? _frameEpoch;
    private readonly Action<bool> _videoWaiting;

    /// <summary>
    /// 绑定视频解码的上下文、输入、配置和回调。
    /// </summary>
    public FFmpegPacketVideoPlaybackWorker(PlaybackWorkerContext context, FFmpegPacketInput input, PlaybackOptions options,
        VideoPlaybackWorkerCallbacks callbacks, Action<bool> videoWaiting)
    {
        _videoWaiting = videoWaiting;
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>
    /// 在后台运行解码任务。
    /// </summary>
    public Task RunAsync(CancellationToken cancellationToken) =>
        PlaybackWorkers.Start(() => DecodeLoop(cancellationToken));

    /// <summary>
    /// 释放当前对象持有的资源。
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        _producerEpoch.Invalidate();
        _context.Timeline.Wake();
    }

    /// <summary>
    /// 读取数据包并循环解码。
    /// </summary>
    // netstandard2.1 尚未命名 MethodImplOptions.AggressiveOptimization (0x0200)。
    // 长驻循环在首帧前编译，避免播放途中在解码线程同步执行 OSR。
    [System.Runtime.CompilerServices.MethodImpl((System.Runtime.CompilerServices.MethodImplOptions)0x0200)]
    private void DecodeLoop(CancellationToken cancellationToken)
    {
        using var wake = cancellationToken.Register(_context.Timeline.Wake);
        var failed = false;

        AVCodecContext* codecContext = null;
        AVFrame* frame = null;
        D3D11HardwareVideoContext? d3d11Hardware = null;
        VaapiHardwareVideoContext? vaapiHardware = null;

        try
        {
            var codec = ffmpeg.avcodec_find_decoder(_input.Stream.CodecParameters->codec_id);
            if (codec == null)
            {
                throw new InvalidOperationException("No FFmpeg video decoder is available for the selected stream.");
            }

            codecContext = AllocateCodecContext(codec);

            FFmpegErrorHelper.ThrowIfError(ffmpeg.avcodec_parameters_to_context(codecContext, _input.Stream.CodecParameters), "avcodec_parameters_to_context");
            ConfigureHardwareDecoder(codec, codecContext, out d3d11Hardware, out vaapiHardware);

            var backend = d3d11Hardware is not null ? "D3D11VA" : vaapiHardware is not null ? "VAAPI" : "Software";
            FluxEngine.Logger.Info(nameof(FFmpegPacketVideoPlaybackWorker),
                $"SessionId={_context.InstanceId} Event=VideoDecoderOpening Backend={backend} Codec={codecContext->codec_id} Size={codecContext->width}x{codecContext->height}");
            var codecOpenResult = ffmpeg.avcodec_open2(codecContext, codec, null);
            if (codecOpenResult < 0 && (d3d11Hardware is not null || vaapiHardware is not null) && _options.VideoAcceleration == VideoAccelerationMode.Auto)
            {
                var failedBackend = d3d11Hardware is not null ? "D3D11VA" : "VAAPI";
                FluxEngine.Logger.Warning(nameof(FFmpegPacketVideoPlaybackWorker),
                    $"SessionId={_context.InstanceId} Event=HardwareDecoderOpenFallback Backend={failedBackend} Error={FFmpegErrorHelper.GetErrorMessage(codecOpenResult)}");
                d3d11Hardware?.Dispose();
                d3d11Hardware = null;
                vaapiHardware?.Dispose();
                vaapiHardware = null;
                ffmpeg.avcodec_free_context(&codecContext);
                codecContext = AllocateCodecContext(codec, softwareFallback: true);

                FFmpegErrorHelper.ThrowIfError(
                    ffmpeg.avcodec_parameters_to_context(codecContext, _input.Stream.CodecParameters), "avcodec_parameters_to_context");
                codecOpenResult = ffmpeg.avcodec_open2(codecContext, codec, null);
            }

            FFmpegErrorHelper.ThrowIfError(codecOpenResult, "avcodec_open2");
            _hardwareActive = d3d11Hardware is not null || vaapiHardware is not null;
            var firstPacket = true;
            var firstFrame = true;

            frame = ffmpeg.av_frame_alloc();
            if (frame == null)
            {
                throw new InvalidOperationException("FFmpeg video frame allocation failed.");
            }

            var frameRate = FrameRateCalculator.FromRationalPair(_input.Stream.AverageFrameRate.num, _input.Stream.AverageFrameRate.den, _input.Stream.RealFrameRate.num, _input.Stream.RealFrameRate.den);
            var fallbackFrameInterval = TimeSpan.FromSeconds(1d / (frameRate > 0 ? frameRate : 25d));
            var initialResync = _context.Current;
            var lastResyncVersion = initialResync.Version;
            _frameEpoch = initialResync.FrameEpoch;
            var scheduler = new PlaybackScheduler(_context, _callbacks,
                _context.Source.Kind == MediaSourceKind.File ? TimeSpan.Zero : TimeSpan.FromMilliseconds(500),
                _options.Network.MaxNetworkFrameDelay);

            using var output = new VideoFrameOutput(_context, _callbacks, _options, _producerEpoch,
                d3d11Hardware, vaapiHardware, frameRate, codecContext->width, codecContext->height, CheckDecoderResult);
            Action flush = output.Flush;
            var local = _context.Source.Kind == MediaSourceKind.File;
            TimeSpan? videoEnd = null;
            bool Deliver(AVFrame* picture, TimeSpan timestamp, TimeSpan duration, long publishedSequence, bool nextKnown)
            {
                var version = lastResyncVersion;
                var action = ScheduleFrame(scheduler, timestamp, duration, nextKnown, version, flush, cancellationToken);
                if (_disposed || cancellationToken.IsCancellationRequested || _context.Current.Version != version ||
                    _frameEpoch?.IsCurrent != true) return false;
                if (action == VideoFrameSchedulingAction.Drop) return true;

                if (!local || duration <= TimeSpan.Zero || timestamp > TimeSpan.MaxValue - duration)
                    videoEnd = null;
                else
                    videoEnd = timestamp + duration;
                var snapshot = _context.Current;
                if (snapshot.Version != version) return false;
                if (!output.ShowOrDefer(picture, timestamp, publishedSequence, snapshot)) return true;
                while (!_disposed && !cancellationToken.IsCancellationRequested)
                {
                    var state = _context.Current;
                    if (state.Version != version || !_frameEpoch.IsCurrent) return false;
                    if (!state.IsPaused) return true;
                    _context.Timeline.Wait(state, cancellationToken);
                }
                return false;
            }

            using var selector = new VideoFrameSelector(_input.Stream.TimeBase, _input.Stream.StartTime,
                fallbackFrameInterval, Deliver);
            selector.Reset(initialResync);
            foreach (var packetLease in FFmpegPacketReader.ReadWithDrain(_input.Packets, () => _disposed, cancellationToken,
                waiting: _videoWaiting))
            {
                using (packetLease)
                {
                    while (!_disposed && !cancellationToken.IsCancellationRequested)
                    {
                        var state = _context.Current;
                        if (!state.HoldVideo) break;
                        output.Flush();
                        _context.Timeline.Wait(state, cancellationToken);
                    }

                    if (_disposed || cancellationToken.IsCancellationRequested)
                        break;

                    ApplyResyncIfNeeded(codecContext, frame, scheduler, selector, output, ref lastResyncVersion);
                    // 同步后只丢弃旧位置的包，保留新位置已经读到的关键包。
                    if (packetLease is not null && packetLease.Generation != _input.PacketGeneration())
                    {
                        continue;
                    }

                    if (packetLease is not null)
                    {
                        _callbacks.PacketConsumed?.Invoke((nint)packetLease.Packet);
                    }
                    // 空包通知解码器输出 B 帧等延迟帧。
                    if (firstPacket && packetLease is not null)
                    {
                        firstPacket = false;
                        FluxEngine.Logger.Info(nameof(FFmpegPacketVideoPlaybackWorker),
                            $"SessionId={_context.InstanceId} Event=VideoFirstPacketSending Bytes={packetLease.Packet->size}");
                    }
                    CheckDecoderResult(VideoDecodeBudget.Send(codecContext, packetLease is null ? null : packetLease.Packet), "avcodec_send_packet");
                    while (!_disposed && !cancellationToken.IsCancellationRequested)
                    {
                        if (ApplyResyncIfNeeded(codecContext, frame, scheduler, selector, output, ref lastResyncVersion))
                        {
                            break;
                        }

                        var receive = VideoDecodeBudget.Receive(codecContext, frame);
                        if (receive == ffmpeg.AVERROR(ffmpeg.EAGAIN) || receive == ffmpeg.AVERROR_EOF)
                        {
                            break;
                        }

                        CheckDecoderResult(receive, "avcodec_receive_frame");
                        if (firstFrame)
                        {
                            firstFrame = false;
                            _input.Stream.SetDecodedVideoDimensions(frame->width, frame->height);
                            FluxEngine.Logger.Info(nameof(FFmpegPacketVideoPlaybackWorker),
                                $"SessionId={_context.InstanceId} Event=VideoFirstFrameDecoded Format={(AVPixelFormat)frame->format} Size={frame->width}x{frame->height}");
                        }
                        var state = _context.Current;
                        if (state.Version != lastResyncVersion || !selector.Push(frame, state, local && _callbacks.BufferedPacketCount() > 0)) break;
                        ffmpeg.av_frame_unref(frame);
                    }
                }
            }
            if (!_disposed && !cancellationToken.IsCancellationRequested &&
                _context.Current.Version == lastResyncVersion && _frameEpoch.IsCurrent)
                selector.Drain();
            if (!cancellationToken.IsCancellationRequested) output.Flush();
            if (!_disposed && !cancellationToken.IsCancellationRequested)
            {
                _context.Timeline.VideoEnded(lastResyncVersion);
                // 排空解码器不表示最后一帧已播放完。沿用可唤醒的时钟等待，不占用命令锁。
                if (videoEnd is { } end) WaitForVideoEnd(end, lastResyncVersion, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            failed = true;

            throw;
        }
        finally
        {
            var cleanupFailure = ReleaseDecoderResources(codecContext, frame, d3d11Hardware, vaapiHardware);
            if (cleanupFailure is not null)
            {
                if (!failed)
                    throw cleanupFailure;
                FluxEngine.Logger.Error(nameof(FFmpegPacketVideoPlaybackWorker),
                    $"SessionId={_context.InstanceId} Event=VideoCleanupFailed", cleanupFailure);
            }
        }
    }

    private void WaitForVideoEnd(TimeSpan end, long version, CancellationToken token)
    {
        while (!_disposed && !token.IsCancellationRequested)
        {
            var state = _context.Current;
            if (state.Version != version || !state.FrameEpoch.IsCurrent) return;
            var remaining = end - _context.Timeline.Read(out _);
            if (remaining <= TimeSpan.Zero) return;
            var wait = state.IsPaused ? Timeout.Infinite :
                (int)Math.Min(int.MaxValue, Math.Ceiling(remaining.TotalMilliseconds / state.Rate));
            _context.Timeline.Wait(state, token, wait);
        }
    }

    private VideoFrameSchedulingAction ScheduleFrame(PlaybackScheduler scheduler, TimeSpan timestamp, TimeSpan duration,
        bool nextKnown, long version, Action flushDeferred, CancellationToken token)
    {
        var reported = false;
        while (!_disposed && !token.IsCancellationRequested)
        {
            var state = _context.Current;
            if (state.Version != version) break;
            if (state.HoldVideo)
            {
                flushDeferred();
                _context.Timeline.Wait(state, token);
                continue;
            }
            if (!state.Started || (!reported && _context.IsLive))
            {
                if (!state.IsPaused && !state.Started && scheduler.NeedsBuffer())
                {
                    _context.Timeline.Wait(state, token, 20);
                    continue;
                }
                var prepare = _context.HasAudioOutput && _context.TimingMode != PlaybackTimingMode.RealtimeLowLatency;
                _context.Timeline.VideoReady(version, timestamp, _context.IsLive, prepare ? _context.AudioPrerollMs : 0);
                reported = true;
                continue;
            }
            // 普通时间定位可用首张画面作片头预览，时间仍由目标位置推进。
            if (state.IsPaused || (state.State == PlaybackState.Seeking && !state.FrameEpoch.IsVideoReady))
                return VideoFrameSchedulingAction.Present;
            var distance = timestamp - _context.Timeline.Read(out _);
            var action = scheduler.Decide(distance, duration, nextKnown, state.Rate, out var waitMs);
            if (action != VideoFrameSchedulingAction.Wait) return action;
            _context.Timeline.Wait(state, token, waitMs);
        }
        return VideoFrameSchedulingAction.Drop;
    }

    /// <summary>
    /// 分配解码上下文，失败时标明是否正在回退。
    /// </summary>
    private static AVCodecContext* AllocateCodecContext(AVCodec* codec, bool softwareFallback = false)
    {
        var codecContext = ffmpeg.avcodec_alloc_context3(codec);
        if (codecContext == null)
        {
            throw new InvalidOperationException(softwareFallback
                ? "FFmpeg video codec context allocation failed during hardware fallback."
                : "FFmpeg video codec context allocation failed.");
        }

        return codecContext;
    }

    /// <summary>
    /// 选择硬件后端并配置解码上下文。
    /// </summary>
    private void ConfigureHardwareDecoder(AVCodec* codec, AVCodecContext* codecContext,
        out D3D11HardwareVideoContext? d3d11Hardware, out VaapiHardwareVideoContext? vaapiHardware)
    {
        d3d11Hardware = null;
        vaapiHardware = null;
        var capabilities = _callbacks.VideoCapabilities();
        string? d3d11Error = null;
        string? vaapiError = null;
        if (_options.VideoAcceleration != VideoAccelerationMode.Disabled && capabilities.SupportsD3D11SharedTexture && D3D11HardwareVideoContext.TryCreate(codec, capabilities.AdapterLuid, _context.InstanceId, out d3d11Hardware, out d3d11Error))
        {
            d3d11Hardware!.ConfigureCodec(codecContext);
        }
        else if (_options.VideoAcceleration != VideoAccelerationMode.Disabled && RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && VaapiHardwareVideoContext.TryCreate(codec, _context.InstanceId, out vaapiHardware, out vaapiError))
        {
            vaapiHardware!.ConfigureCodec(codecContext);
        }
        else if (_options.VideoAcceleration == VideoAccelerationMode.RequireHardware)
        {
            throw new InvalidOperationException(d3d11Error ?? vaapiError ?? "No compatible hardware video output was configured.");
        }
    }

    /// <summary>
    /// 按原有顺序释放资源，汇总硬件上下文清理错误。
    /// </summary>
    private AggregateException? ReleaseDecoderResources(AVCodecContext* codecContext, AVFrame* frame,
        D3D11HardwareVideoContext? d3d11Hardware, VaapiHardwareVideoContext? vaapiHardware)
    {
        var cleanupErrors = new List<Exception>();
        Release(() => d3d11Hardware?.Dispose());
        Release(() => vaapiHardware?.Dispose());
        if (frame != null)
            ffmpeg.av_frame_free(&frame);
        if (codecContext != null)
            ffmpeg.avcodec_free_context(&codecContext);
        return cleanupErrors.Count > 0 ? new AggregateException("视频解码资源释放失败。", cleanupErrors) : null;

        // 硬件上下文释放失败也不跳过其它解码资源。
        void Release(Action release)
        {
            try
            {
                release();
            }
            catch (Exception exception)
            {
                cleanupErrors.Add(exception);
            }
        }
    }

    /// <summary>
    /// 发现新的同步请求时重置解码状态。
    /// </summary>
    private bool ApplyResyncIfNeeded(AVCodecContext* codecContext, AVFrame* frame, PlaybackScheduler scheduler,
        VideoFrameSelector selector, VideoFrameOutput output, ref long lastResyncVersion)
    {
        var state = _context.Current;
        if (state.Version == lastResyncVersion) return false;
        lastResyncVersion = state.Version;
        _frameEpoch = state.FrameEpoch;
        selector.Reset(state);
        output.DiscardPending();
        ffmpeg.avcodec_flush_buffers(codecContext);
        ffmpeg.av_frame_unref(frame);
        scheduler.Reset();
        return true;
    }
}
