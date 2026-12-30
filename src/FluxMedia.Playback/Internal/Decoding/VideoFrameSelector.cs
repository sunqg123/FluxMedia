using FFmpeg.AutoGen;
using FluxMedia.FFmpeg.Extensions;

namespace FluxMedia.Playback.Internal;

/// <summary>预滚与本地顺序播放共用一帧原生引用，按相邻 PTS 确定帧的有效区间。</summary>
internal sealed unsafe class VideoFrameSelector(AVRational timeBase, TimeSpan origin, TimeSpan nominal,
    VideoFrameSelector.Deliver deliver) : IDisposable
{
    public delegate bool Deliver(AVFrame* frame, TimeSpan timestamp, TimeSpan duration, long sequence, bool nextKnown);

    private AVFrame* _candidate;
    private TimeSpan _candidateTime;
    private TimeSpan _candidateDuration;
    private bool _hasCandidate;
    private long _sequence;
    private TimeSpan? _target;
    private TimeSpan? _previous;
    private bool _exact;

    public void Reset(PlaybackSnapshot state)
    {
        ClearCandidate();
        _sequence = 0;
        _target = state.Position > TimeSpan.Zero ? state.Position : null;
        _exact = state.ExactFrame;
        _previous = null;
    }

    public bool Push(AVFrame* frame, PlaybackSnapshot state, bool canLookAhead)
    {
        var valid = timeBase.TryGetMediaTime(frame->best_effort_timestamp, origin, out var pts);
        if (!valid) pts = _previous.HasValue ? _previous.Value + nominal : state.Position;
        var interval = _previous is { } previous && pts > previous ? pts - previous : nominal;
        _previous = pts;
        var seconds = frame->duration * ffmpeg.av_q2d(timeBase);
        var duration = seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds
            ? TimeSpan.FromSeconds(seconds) : interval;
        var sequence = _sequence++;
        var seeking = _target.HasValue;
        if (_target is { } target)
        {
            if (pts < target)
            {
                state.FrameEpoch.AdvancePreroll();
                if (!_exact) Retain(frame, pts, duration);
                return true;
            }

            _target = null;
            if (pts == target) ClearCandidate();
        }

        if (_hasCandidate)
        {
            // 预览命中前一帧时，保持后继帧直到恢复或切代。
            var known = valid && pts > _candidateTime;
            var span = known ? pts - _candidateTime : _candidateDuration;
            if (!deliver(_candidate, _candidateTime, span, sequence - 1, known)) return false;
            ClearCandidate();
        }

        // 起播和定位不能依赖下一包。直播、队列缺包、PTS 缺失均直接调度。
        if (canLookAhead && valid && !seeking && state.Started && state.PlayIntent && state.FrameEpoch.IsVideoReady)
        {
            Retain(frame, pts, duration);
            return true;
        }
        return deliver(frame, pts, duration, sequence, false);
    }

    public void Drain()
    {
        if (!_hasCandidate) return;
        deliver(_candidate, _candidateTime, _candidateDuration, _sequence - 1, false);
        ClearCandidate();
    }

    private void Retain(AVFrame* frame, TimeSpan timestamp, TimeSpan duration)
    {
        if (_candidate == null) _candidate = ffmpeg.av_frame_alloc();
        if (_candidate == null) throw new OutOfMemoryException();
        ClearCandidate();
        ffmpeg.av_frame_move_ref(_candidate, frame);
        _candidateTime = timestamp;
        _candidateDuration = duration;
        _hasCandidate = true;
    }

    private void ClearCandidate()
    {
        if (!_hasCandidate) return;
        ffmpeg.av_frame_unref(_candidate);
        _hasCandidate = false;
    }

    public void Dispose()
    {
        var frame = _candidate;
        _candidate = null;
        if (frame != null) ffmpeg.av_frame_free(&frame);
    }
}
