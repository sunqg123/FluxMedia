namespace FluxMedia.Core.Models;

/// <summary>
/// 失效后拒绝该代尚未消费的所有视频帧。
/// </summary>
internal sealed class VideoFrameEpoch
{
    /// <summary>
    /// 全进程递增的帧代次编号。
    /// </summary>
    private static long _nextId;

    /// <summary>
    /// 用于关联核心出帧和显示提交日志。
    /// </summary>
    public long Id { get; } = Interlocked.Increment(ref _nextId);

    /// <summary>
    /// 当前代是否仍有效。
    /// </summary>
    private int _valid = 1;

    /// <summary>
    /// 已解码、但仍早于跳转目标的帧数。
    /// </summary>
    private int _prerollFrames;

    /// <summary>
    /// 本代视频已出帧或已无后续帧，可以开始输出音频。
    /// </summary>
    private bool _videoReady;

    /// <summary>
    /// 读取跨线程失效状态。
    /// </summary>
    public bool IsCurrent => Volatile.Read(ref _valid) != 0;

    /// <summary>
    /// 读取本代预滚解码进度。
    /// </summary>
    public int PrerollFrames => Volatile.Read(ref _prerollFrames);

    /// <summary>
    /// 音频首批采样能否进入设备。
    /// </summary>
    public bool IsVideoReady => Volatile.Read(ref _videoReady);

    /// <summary>
    /// 记下已解码的目标前帧，供跳转等待检测进展。
    /// </summary>
    public void AdvancePreroll() => Interlocked.Increment(ref _prerollFrames);

    /// <summary>
    /// 通知同代音频线程视频已就绪或已排空。
    /// </summary>
    public void MarkVideoReady() => Volatile.Write(ref _videoReady, true);

    /// <summary>
    /// 一次性废弃当前代。
    /// </summary>
    public void Invalidate() => Interlocked.Exchange(ref _valid, 0);
}
