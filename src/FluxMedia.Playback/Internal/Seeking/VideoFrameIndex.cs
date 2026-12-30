using FFmpeg.AutoGen;
using FluxMedia.FFmpeg.Extensions;
using FluxMedia.FFmpeg.Native;
using FluxMedia.FFmpeg.Pipeline;

namespace FluxMedia.Playback.Internal;

/// <summary>按显示顺序增量解码，按路径、长度和修改时间共享已验证的时间戳。</summary>
internal sealed class VideoFrameIndex
{
    private static readonly Dictionary<(string, long, long), VideoFrameIndex> Cache = new();
    private readonly (string Path, long Size, long Modified) _key;
    private int _users;
    private readonly List<TimeSpan> _timestamps = new();
    private readonly object _sync = new();
    private Cursor? _cursor;
    private Task _batch = Task.CompletedTask;
    private volatile bool _complete;
    private Exception? _error;

    private VideoFrameIndex((string, long, long) key) => _key = key;
    public bool Complete => _complete;
    public int Count { get { lock (_sync) return _timestamps.Count; } }
    public TimeSpan this[int index] { get { lock (_sync) return _timestamps[index]; } }

    public static VideoFrameIndex Acquire(string path)
    {
        var file = new FileInfo(path);
        var key = (file.FullName, file.Length, file.LastWriteTimeUtc.Ticks);
        lock (Cache)
        {
            if (!Cache.TryGetValue(key, out var index))
                Cache[key] = index = new VideoFrameIndex(key);
            index._users++;
            return index;
        }
    }

    public async Task ReleaseAsync()
    {
        lock (Cache)
        {
            if (--_users != 0) return;
            // 空闲缓存只保留小型的完整索引，不保留文件句柄或解码器。
            if (_complete && _timestamps.Count <= 1_000_000)
            {
                var idle = Cache.Values.Where(x => x._users == 0).ToArray();
                if (idle.Length > 4)
                    Cache.Remove(idle.First(x => x != this)._key);
                return;
            }
            Cache.Remove(_key);
        }
        await _batch.ConfigureAwait(false);
        _cursor?.Dispose();
    }

    public int? Find(TimeSpan time)
    {
        lock (_sync)
        {
            if (_timestamps.Count == 0 || (!_complete && time > _timestamps[^1])) return null;
            var i = _timestamps.BinarySearch(time);
            return i >= 0 ? i : Math.Max(0, ~i - 1);
        }
    }

    // 一个文件只允许一个扫描任务。每批之后检查取消，命中后最多再读一批，空闲时不占用线程。
    public async Task EnsureAsync(long? frame, TimeSpan? time, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task batch;
            lock (_sync)
            {
                if (_error != null) throw new InvalidOperationException(_error.Message, _error);
                if (_complete) return;
                long? target = frame ?? (time.HasValue ? Find(time.Value) : null);
                var ready = target < _timestamps.Count;
                if (ready && (!_batch.IsCompleted || target + 8 < _timestamps.Count)) return;
                if (_batch.IsCompleted)
                    _batch = Task.Run(DecodeBatch);
                if (ready) return;
                batch = _batch;
            }
            await batch.ConfigureAwait(false);
        }
    }

    private void DecodeBatch()
    {
        try
        {
            _cursor ??= new Cursor(_key.Path);
            for (var i = 0; i < 32; i++)
            {
                if (!_cursor.TryRead(out var pts))
                {
                    if (Count == 0) throw new InvalidOperationException("视频没有可解码的画面。");
                    _cursor.Dispose();
                    _cursor = null;
                    _complete = true;
                    return;
                }
                lock (_sync)
                {
                    if (_timestamps.Count > 0 && pts <= _timestamps[^1])
                        throw new InvalidOperationException("视频时间戳重复或倒退，无法按帧精确定位。");
                    _timestamps.Add(pts);
                }
            }
        }
        catch (Exception ex)
        {
            _cursor?.Dispose();
            _cursor = null;
            lock (_sync) _error = ex;
        }
    }

    private sealed unsafe class Cursor : IDisposable
    {
        private AVFormatContext* _format;
        private AVCodecContext* _decoder;
        private AVFrame* _frame;
        private AVPacket* _packet;
        private AVStream* _stream;
        private TimeSpan _origin;

        public Cursor(string path)
        {
            AVFormatContext* format = null;
            try
            {
                try
                {
                    FFmpegErrorHelper.ThrowIfError(ffmpeg.avformat_open_input(&format, path, null, null), "open frame index");
                }
                finally { _format = format; }
                FFmpegErrorHelper.ThrowIfError(ffmpeg.avformat_find_stream_info(format, null), "read frame index streams");
                for (var i = 0; i < format->nb_streams; i++)
                {
                    var candidate = format->streams[i];
                    if (candidate != null && candidate->codecpar != null &&
                        candidate->codecpar->codec_type == AVMediaType.AVMEDIA_TYPE_VIDEO)
                    {
                        _stream = candidate;
                        break;
                    }
                }
                if (_stream == null) throw new InvalidOperationException("没有可用视频轨道。");
                _origin = FFmpegSharedDemuxer.MediaStartTime(format, _stream);
                var codec = ffmpeg.avcodec_find_decoder(_stream->codecpar->codec_id);
                if (codec == null) throw new InvalidOperationException("没有可用的视频解码器。");
                _decoder = ffmpeg.avcodec_alloc_context3(codec);
                _frame = ffmpeg.av_frame_alloc();
                _packet = ffmpeg.av_packet_alloc();
                if (_decoder == null || _frame == null || _packet == null) throw new OutOfMemoryException();
                FFmpegErrorHelper.ThrowIfError(ffmpeg.avcodec_parameters_to_context(_decoder, _stream->codecpar), "copy frame index codec");
                _decoder->thread_count = 1;
                FFmpegErrorHelper.ThrowIfError(ffmpeg.avcodec_open2(_decoder, codec, null), "open frame index codec");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool TryRead(out TimeSpan pts)
        {
            pts = default;
            while (true)
            {
                var result = VideoDecodeBudget.Receive(_decoder, _frame);
                if (result == ffmpeg.AVERROR_EOF) return false;
                if (result != ffmpeg.AVERROR(ffmpeg.EAGAIN))
                {
                    FFmpegErrorHelper.ThrowIfError(result, "decode frame index");
                    if (!_stream->time_base.TryGetMediaTime(_frame->best_effort_timestamp, _origin, out pts))
                        throw new InvalidOperationException("视频时间戳缺失，无法按帧精确定位。");
                    ffmpeg.av_frame_unref(_frame);
                    return true;
                }
                var read = ffmpeg.av_read_frame(_format, _packet);
                var eof = read == ffmpeg.AVERROR_EOF;
                if (!eof) FFmpegErrorHelper.ThrowIfError(read, "read frame index");
                if (eof || _packet->stream_index == _stream->index)
                    FFmpegErrorHelper.ThrowIfError(VideoDecodeBudget.Send(_decoder, eof ? null : _packet), "send frame index");
                ffmpeg.av_packet_unref(_packet);
            }
        }

        public void Dispose()
        {
            fixed (AVPacket** packet = &_packet) ffmpeg.av_packet_free(packet);
            fixed (AVFrame** frame = &_frame) ffmpeg.av_frame_free(frame);
            fixed (AVCodecContext** decoder = &_decoder) ffmpeg.avcodec_free_context(decoder);
            fixed (AVFormatContext** format = &_format) ffmpeg.avformat_close_input(format);
        }
    }
}
