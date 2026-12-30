using FFmpeg.AutoGen;
using FluxMedia.Core.Models;
using FluxMedia.FFmpeg.Extensions;
using FluxMedia.FFmpeg.Native;
using FluxMedia.FFmpeg.Pipeline;
using FluxMedia.Playback.Internal.Audio;

namespace FluxMedia.Playback.Internal;

/// <summary>
/// 消费音频包并输出解码后的 PCM 数据。
/// </summary>
internal sealed unsafe class FFmpegPacketAudioPlaybackWorker : IDisposable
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
    private readonly AudioPlaybackWorkerCallbacks _callbacks;

    private readonly AudioRenderer _renderer;
    public bool DeviceStalled => _renderer.DeviceStalled;
    public AudioClockSnapshot Clock => _renderer.Clock;
    public void VolumeChanged() => _renderer.VolumeChanged();

    /// <summary>
    /// 是否已释放资源。
    /// </summary>
    private volatile bool _disposed;

    /// <summary>
    /// 独立换速请求与确认入口。
    /// </summary>
    private readonly PlaybackRateController _rates;
    /// <summary>
    /// 本工作器所属管线代次。
    /// </summary>
    private readonly long _rateGeneration;
    /// <summary>
    /// 当前媒体允许的滤镜级数。
    /// </summary>
    private readonly int _stageBudget;

    /// <summary>
    /// 绑定音频解码的上下文、输入、设备和回调。
    /// </summary>
    public FFmpegPacketAudioPlaybackWorker(
        PlaybackWorkerContext context,
        FFmpegPacketInput input,
        IAudioOutputDevice output,
        AudioPlaybackWorkerCallbacks callbacks,
        PlaybackRateController rates,
        long rateGeneration,
        int stageBudget)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _input = input ?? throw new ArgumentNullException(nameof(input));
        _callbacks = callbacks ?? throw new ArgumentNullException(nameof(callbacks));
        _renderer = new AudioRenderer(context, output, callbacks);
        _rates = rates;
        _rateGeneration = rateGeneration;
        _stageBudget = stageBudget;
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
        // 先撤销提交资格，与最后一次 Applied 通知确定唯一先后顺序。
        _rates.AudioExited(_rateGeneration, completed: false, faulted: false);
        _disposed = true;
        _renderer.Retire();
    }

    /// <summary>
    /// 读取数据包并循环解码。
    /// </summary>
    private void DecodeLoop(CancellationToken cancellationToken)
    {
        using var wake = cancellationToken.Register(_context.Timeline.Wake);
        var failed = false;

        AVCodecContext* codecContext = null;
        AVFrame* frame = null;
        FFmpegAudioTempo? tempo = null;

        try
        {
            var codec = ffmpeg.avcodec_find_decoder(_input.Stream.CodecParameters->codec_id);
            if (codec == null)
            {
                throw new InvalidOperationException("No FFmpeg audio decoder is available for the selected stream.");
            }

            codecContext = ffmpeg.avcodec_alloc_context3(codec);
            if (codecContext == null)
            {
                throw new InvalidOperationException("FFmpeg audio codec context allocation failed.");
            }

            FFmpegErrorHelper.ThrowIfError(ffmpeg.avcodec_parameters_to_context(codecContext, _input.Stream.CodecParameters), "avcodec_parameters_to_context");
            // AAC 等解码器裁掉编码器填充采样时，需要包时间基才能同步修正时间戳。
            // 在第一次进入设备前完成对共享流描述的全部读取。
            var timeBase = _input.Stream.TimeBase;
            var startTime = _input.Stream.StartTime;
            codecContext->pkt_timebase = timeBase;
            FFmpegErrorHelper.ThrowIfError(ffmpeg.avcodec_open2(codecContext, codec, null), "avcodec_open2");

            var sampleRate = codecContext->sample_rate > 0 ? codecContext->sample_rate : 48000;
            var outputChannels = codecContext->ch_layout.nb_channels > 0 ? Math.Min((int)codecContext->ch_layout.nb_channels, 2) : 2;

            tempo = new FFmpegAudioTempo(codecContext, sampleRate, outputChannels, _context.Current.Rate, _stageBudget);

            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed)
                throw new OperationCanceledException();
            var initialResync = _context.Current;
            _renderer.Initialize(sampleRate, outputChannels, codecContext->frame_size, initialResync.Version);
            var jitter = TimeSpan.FromSeconds(Math.Clamp(2 * ffmpeg.av_q2d(timeBase), 0.002, 0.010));
            frame = ffmpeg.av_frame_alloc();
            if (frame == null)
            {
                throw new InvalidOperationException("FFmpeg audio frame allocation failed.");
            }

            var lastResyncVersion = initialResync.Version;
            var initialPosition = initialResync.Position;
            var nextFrameTime = initialPosition;
            TimeSpan? prerollDropUntil = initialPosition > TimeSpan.Zero ? initialPosition : null;
            TempoPcmConsumer consume = (pcm, samples, rate) =>
                _renderer.Write(pcm, samples, rate, lastResyncVersion, cancellationToken);
            var codecHandle = (nint)codecContext;
            // 只在滤镜调用之间处理请求，不能在 WritePcm 内递归排空旧图。
            void ServiceControls()
            {
                var sync = _context.Current;
                if (_disposed || cancellationToken.IsCancellationRequested) return;
                _renderer.Synchronize(sync);
                if (sync.IsPaused || sync.Version != lastResyncVersion || (_renderer.Available && !sync.Started)) return;
                tempo = ApplyRateRequest((AVCodecContext*)codecHandle, tempo!, sampleRate, outputChannels, lastResyncVersion, consume);
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed)
                throw new OperationCanceledException();
            _rates.AudioReady(_rateGeneration);
            foreach (var packetLease in FFmpegPacketReader.ReadWithDrain(_input.Packets, () => _disposed, cancellationToken,
                ServiceControls, () => _rates.ChangeSignal))
            {
                using (packetLease)
                {
                    while (!_disposed && !cancellationToken.IsCancellationRequested)
                    {
                        ApplyResyncIfNeeded(codecContext, frame, ref tempo, sampleRate, outputChannels, ref lastResyncVersion, ref prerollDropUntil, ref nextFrameTime);
                        var state = _context.Current;
                        if (state.Version != lastResyncVersion) continue;
                        _renderer.Synchronize(state);
                        if (!state.IsPaused) break;
                        _context.Timeline.Wait(state, cancellationToken);
                    }
                    if (_disposed || cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    // 同步后只丢弃旧位置的包，保留新位置已经读到的关键包。
                    if (packetLease is not null && packetLease.Generation != _input.PacketGeneration())
                    {
                        continue;
                    }

                    ServiceControls();
                    if (_disposed || cancellationToken.IsCancellationRequested) break;

                    if (packetLease is not null)
                        _callbacks.PacketConsumed?.Invoke((nint)packetLease.Packet);
                    FFmpegErrorHelper.ThrowIfError(ffmpeg.avcodec_send_packet(codecContext, packetLease is null ? null : packetLease.Packet), "avcodec_send_packet");
                    while (!_disposed && !cancellationToken.IsCancellationRequested)
                    {
                        if (ApplyResyncIfNeeded(codecContext, frame, ref tempo, sampleRate, outputChannels, ref lastResyncVersion, ref prerollDropUntil, ref nextFrameTime))
                        {
                            break;
                        }

                        var receive = ffmpeg.avcodec_receive_frame(codecContext, frame);
                        if (receive == ffmpeg.AVERROR(ffmpeg.EAGAIN) || receive == ffmpeg.AVERROR_EOF)
                        {
                            break;
                        }

                        FFmpegErrorHelper.ThrowIfError(receive, "avcodec_receive_frame");
                        var currentTime = FrameTimestamp(frame, timeBase, startTime, sampleRate, ref nextFrameTime);
                        if (prerollDropUntil is { } target && nextFrameTime <= target)
                        {
                            ffmpeg.av_frame_unref(frame);
                            continue;
                        }

                        ServiceControls();
                        var discontinuity = _renderer.Timeline.HasDiscontinuity(currentTime, jitter);
                        if (discontinuity)
                        {
                            // 先按旧时间线送完滤镜尾音，避免将它错误标记为新段采样。
                            var rate = tempo!.Rate;
                            tempo.Complete(consume);
                            tempo.Dispose();
                            tempo = new FFmpegAudioTempo(codecContext, sampleRate, outputChannels, rate, _stageBudget);
                            _renderer.ResetDrift();
                        }
                        _renderer.Timeline.AcceptInput(currentTime, nextFrameTime, prerollDropUntil ?? TimeSpan.Zero, discontinuity, _context.IsLive);
                        prerollDropUntil = null;
                        tempo!.Push(frame, consume);
                        ffmpeg.av_frame_unref(frame);
                    }
                }
            }

            // 排空变速滤镜，保留末尾采样。
            if (!_disposed && !cancellationToken.IsCancellationRequested)
                tempo!.Complete(consume);

            _renderer.Drain(cancellationToken);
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
            var cleanupErrors = new List<Exception>();
            Release(() => tempo?.Dispose());
            if (frame != null)
                ffmpeg.av_frame_free(&frame);
            if (codecContext != null)
                ffmpeg.avcodec_free_context(&codecContext);
            // 设备 Stop/Dispose 也可能阻塞，先归还独立解码资源，再在看门狗保护下关闭设备。
            Release(_renderer.Stop);
            Release(_renderer.CloseDevice);
            var cleanupFailure = cleanupErrors.Count > 0 ? new AggregateException("音频解码资源释放失败。", cleanupErrors) : null;
            _rates.AudioExited(_rateGeneration, !failed && cleanupFailure is null && !_disposed && !cancellationToken.IsCancellationRequested,
                faulted: failed || cleanupFailure is not null);
            if (cleanupFailure is not null)
            {
                if (!failed)
                    throw cleanupFailure;
                FluxEngine.Logger.Error(nameof(FFmpegPacketAudioPlaybackWorker),
                    $"SessionId={_context.InstanceId} Event=AudioCleanupFailed", cleanupFailure);
            }

            // 设备停止失败也必须继续归还滤镜和解码器。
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
    }

    /// <summary>
    /// 准备候选图，取得提交资格后才排尾音并替换。
    /// </summary>
    private FFmpegAudioTempo ApplyRateRequest(AVCodecContext* codec, FFmpegAudioTempo active,
        int sampleRate, int channels, long resyncVersion, TempoPcmConsumer consume)
    {
        var request = _rates.Peek(_rateGeneration, resyncVersion);
        if (request is null)
            return active;
        if (request.Rate == active.Rate)
        {
            if (_rates.TryBeginCommit(request, _rateGeneration, resyncVersion))
                _rates.Applied(request, _rateGeneration, resyncVersion);
            return active;
        }
        FFmpegAudioTempo replacement;
        try
        {
            replacement = new FFmpegAudioTempo(codec, sampleRate, channels, request.Rate, _stageBudget, request.Stages);
        }
        catch (Exception error)
        {
            _rates.BuildFailed(request, _rateGeneration, resyncVersion, error);
            return active;
        }
        if (!_rates.TryBeginCommit(request, _rateGeneration, resyncVersion))
        {
            replacement.Dispose();
            return active;
        }
        try
        {
            active.Complete(consume);
            active.Dispose();
        }
        catch (Exception error)
        {
            replacement.Dispose();
            _rates.CommitFailed(request, _rateGeneration, error);
            throw;
        }
        _rates.Applied(request, _rateGeneration, resyncVersion);
        return replacement;
    }

    /// <summary>
    /// 发现新的同步请求时重置解码状态。
    /// </summary>
    private bool ApplyResyncIfNeeded(
        AVCodecContext* codecContext, AVFrame* frame, ref FFmpegAudioTempo? tempo, int sampleRate, int channels, ref long lastResyncVersion, ref TimeSpan? prerollDropUntil, ref TimeSpan nextFrameTime)
    {
        var request = _context.Current;
        if (request.Version == lastResyncVersion)
        {
            return false;
        }

        lastResyncVersion = request.Version;
        ffmpeg.avcodec_flush_buffers(codecContext);
        if (frame != null)
        {
            ffmpeg.av_frame_unref(frame);
        }

        tempo?.Dispose();
        tempo = new FFmpegAudioTempo(codecContext, sampleRate, channels, request.Rate, _stageBudget);
        _renderer.Reset(request.Version);
        prerollDropUntil = request.Position;
        nextFrameTime = request.Position;
        return true;
    }

    /// <summary>
    /// 优先使用帧时间戳，缺失时按采样时长接续。
    /// </summary>
    private static TimeSpan FrameTimestamp(AVFrame* frame, AVRational timeBase, TimeSpan timestampOrigin, int sampleRate, ref TimeSpan nextFrameTime)
    {
        var current = timeBase.TryGetMediaTime(frame->best_effort_timestamp, timestampOrigin, out var timestamp)
            ? timestamp : nextFrameTime;
        var rate = frame->sample_rate > 0 ? frame->sample_rate : sampleRate;
        nextFrameTime = rate > 0 ? current + TimeSpan.FromSeconds(frame->nb_samples / (double)rate) : current;
        return current;
    }
}
