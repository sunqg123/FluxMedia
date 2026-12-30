using FluxMedia.Core.Models;
using FluxMedia.Playback.Internal;

namespace FluxMedia.Playback;

internal sealed partial class PlaybackSession
{
    private volatile VideoFrameIndex? _frameIndex;
    internal long? TotalFrames => _frameIndex is { Complete: true } index ? index.Count : CurrentMediaInfo?.VideoFrameCount;
    internal long? CurrentFrameIndex => _transport.VideoPosition is { } pts ? _frameIndex?.Find(pts) : null;
    internal bool CanStepFrames => CanSeek && CurrentSource?.Kind == MediaSourceKind.File
        && State is PlaybackState.Ready or PlaybackState.Paused or PlaybackState.Playing or PlaybackState.Seeking or PlaybackState.Completed;

    internal ValueTask<PlaybackResult> PrepareFrameIndexAsync(CancellationToken token) =>
        EnsureIndexAsync(null, null, token);

    private async ValueTask<PlaybackResult> EnsureIndexAsync(long? frame, TimeSpan? time, CancellationToken token)
    {
        if (!CanStepFrames || CurrentSource is not { } source)
            return ControlFailure(PlaybackError.NotSeekable, "逐帧浏览需要已打开且可定位的本地视频。");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(OperationToken, token);
        try
        {
            var index = _frameIndex ??= VideoFrameIndex.Acquire(source.Uri);
            await index.EnsureAsync(frame, time, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            return PlaybackResult.Success();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ControlFailure(PlaybackError.SeekFailed, ex.Message);
        }
    }

    // Player 的命令锁保证相对步进在上一次定位实际完成之后计算，不能通过拖动合并器。
    internal async ValueTask<PlaybackResult> StepAsync(long? absolute, int delta, CancellationToken token, TimeSpan? time = null)
    {
        if (absolute < 0 || time < TimeSpan.Zero)
            return ControlFailure(PlaybackError.SeekFailed, "帧号或媒体时间不能为负。");
        if (!CanStepFrames)
            return ControlFailure(PlaybackError.NotSeekable, "当前媒体状态不能逐帧定位。");
        return await _seeking.RunExactAsync(() => StepCoreAsync(absolute, delta, token, time), token).ConfigureAwait(false);
    }

    private async ValueTask<PlaybackResult> StepCoreAsync(long? absolute, int delta, CancellationToken token, TimeSpan? time)
    {
        if (State == PlaybackState.Playing && CanStepFrames && absolute is null && time is null)
        {
            var paused = await PauseAsync(token).ConfigureAwait(false);
            if (!paused.IsSuccess) return paused;
        }
        var position = time ?? _transport.VideoPosition ?? CurrentTime;
        var ready = await EnsureIndexAsync(absolute, position, token).ConfigureAwait(false);
        if (!ready.IsSuccess) return ready;
        var index = _frameIndex!;
        var frame = absolute ?? ((long)index.Find(position)!.Value + delta);
        if (delta > 0 && frame >= index.Count && !index.Complete)
        {
            ready = await EnsureIndexAsync(frame, null, token).ConfigureAwait(false);
            if (!ready.IsSuccess) return ready;
        }
        if (frame < 0 || frame >= index.Count)
            return ControlFailure(PlaybackError.SeekFailed, $"帧索引超出范围 0～{index.Count - 1}。");
        token.ThrowIfCancellationRequested();
        var target = index[(int)frame];
        var result = await ExecuteSerializedSeekAsync(null, OperationToken, target, token).ConfigureAwait(false);
        if (result.IsSuccess && (_transport.VideoPosition != target || CurrentTime != target || State != PlaybackState.Paused))
            return ControlFailure(PlaybackError.SeekFailed, $"未命中指定帧 {frame}，实际时间为 {CurrentTime}。");
        return result;
    }
}
