namespace FluxMedia.Playback;

public sealed partial class Player
{
    /// <summary>容器报告的帧率，变帧率素材请以实际帧时间戳为准。</summary>
    public double? FrameRate => _session.CurrentMediaInfo?.VideoFrameRate;

    /// <summary>索引建立后为实际解码帧数，之前使用容器帧数，未知时为空。</summary>
    public long? TotalFrames => _session.TotalFrames;

    /// <summary>从零开始的帧索引，建立索引前为空。</summary>
    public long? CurrentFrameIndex => _session.CurrentFrameIndex;

    /// <summary>当前本地视频能否进入逐帧浏览。</summary>
    public bool CanStepFrames => !_disposed && _session.CanStepFrames;

    /// <summary>扫描当前本地视频并缓存显示时间戳。普通播放和时间跳转无需提前扫描。</summary>
    public ValueTask<PlaybackResult> PrepareFrameIndexAsync(CancellationToken cancellationToken = default) =>
        ExecuteCommandAsync(_session.PrepareFrameIndexAsync, cancellationToken);

    /// <summary>按零基显示帧号精确定位并保持暂停，首次调用自动建立索引。</summary>
    public ValueTask<PlaybackResult> SeekFrameAsync(long index, CancellationToken cancellationToken = default) =>
        ExecuteCommandAsync(token => _session.StepAsync(index, 0, token), cancellationToken);

    /// <summary>按本地视频的实际时间戳选取覆盖目标的帧并暂停。到达片尾时保留最后一帧。</summary>
    public ValueTask<PlaybackResult> SeekExactAsync(TimeSpan position, CancellationToken cancellationToken = default) =>
        ExecuteCommandAsync(token => _session.StepAsync(null, 0, token, position), cancellationToken);

    /// <summary>显示下一帧并暂停，末帧处返回失败且保持位置。</summary>
    public ValueTask<PlaybackResult> NextFrameAsync(CancellationToken cancellationToken = default) =>
        ExecuteCommandAsync(token => _session.StepAsync(null, 1, token), cancellationToken);

    /// <summary>显示上一帧并暂停，首帧处返回失败且保持位置。</summary>
    public ValueTask<PlaybackResult> PreviousFrameAsync(CancellationToken cancellationToken = default) =>
        ExecuteCommandAsync(token => _session.StepAsync(null, -1, token), cancellationToken);
}
