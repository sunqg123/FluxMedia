namespace FluxMedia.Playback;

/// <summary>
/// 播放健康状态及异常原因。
/// </summary>
public sealed record PlaybackHealthDiagnosticInfo
{
    /// <summary>
    /// 已确认失败时为 false，其他情况未作健康判定。
    /// </summary>
    public bool? IsHealthy
    {
        get; init;
    }

    /// <summary>
    /// 原因。
    /// </summary>
    public string? Reason
    {
        get; init;
    }

    /// <summary>
    /// 视频缓冲时长。
    /// </summary>
    public TimeSpan? VideoBufferedDuration
    {
        get; init;
    }

    /// <summary>
    /// 音频缓冲时长。
    /// </summary>
    public TimeSpan? AudioBufferedDuration
    {
        get; init;
    }

    /// <summary>
    /// 音频设备延迟。
    /// </summary>
    public TimeSpan? AudioDeviceDelay
    {
        get; init;
    }

    /// <summary>当前视频压缩包队列。</summary>
    public PacketQueueDiagnosticInfo? VideoPackets { get; init; }
    /// <summary>当前音频压缩包队列。</summary>
    public PacketQueueDiagnosticInfo? AudioPackets { get; init; }

    /// <summary>
    /// 检查时刻。
    /// </summary>
    public DateTimeOffset CheckedAt
    {
        get; init;
    }
}

/// <summary>在诊断请求时读取队列，等待时长包含暂停或合法反压，不等于故障时间。</summary>
public sealed record PacketQueueDiagnosticInfo(
    int Count, long Bytes, TimeSpan Duration, bool AtReadAheadTarget, bool Completed,
    TimeSpan? SinceLastRead, TimeSpan CurrentWriteWait, TimeSpan TotalWriteWait)
{
    /// <summary>进入当前等待时的触发条件。None 表示此刻未在等待写入。</summary>
    public PacketQueueWaitReason WaitReason { get; init; }
}

/// <summary>区分正常限流与容量耗尽，不能单独作为故障判据。</summary>
public enum PacketQueueWaitReason { None, ReadAhead, Capacity, Paused, Preparing }
