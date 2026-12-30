namespace FluxMedia.Playback.Internal.Audio;

/// <summary>
/// 平台音频设备契约，播放管线只提交 PCM。
/// </summary>
internal interface IAudioOutputDevice : IDisposable
{
    /// <summary>
    /// 是否可用。
    /// </summary>
    bool IsAvailable
    {
        get;
    }

    /// <summary>
    /// 设备已具备开始播放第一批采样的条件。
    /// </summary>
    bool IsPrimed { get; }

    /// <summary>
    /// 后端名称。
    /// </summary>
    string BackendName
    {
        get;
    }

    /// <summary>
    /// 最近错误。
    /// </summary>
    string? LastError
    {
        get;
    }

    /// <summary>
    /// 当前运行状态。
    /// </summary>
    AudioOutputState State
    {
        get;
    }

    /// <summary>
    /// 按采样率和声道数初始化 PCM 音频输出。
    /// </summary>
    void Initialize(int sampleRate, int channels, AudioBufferPlan plan);

    /// <summary>
    /// 启动或恢复音频输出。
    /// </summary>
    void Play();

    /// <summary>
    /// 暂停音频输出。
    /// </summary>
    void Pause();

    /// <summary>
    /// 停止当前处理并保留必要的清理状态。
    /// </summary>
    void Stop();

    /// <summary>
    /// 清空缓存内容并重置相关状态。
    /// </summary>
    void Clear();

    /// <summary>
    /// 设置音量和静音状态。
    /// </summary>
    void SetVolume(double volume, bool muted);

    /// <summary>
    /// 同时采集软件队列时长和设备延迟，避免重复计算刚移交的采样。
    /// </summary>
    TimeSpan GetBufferedDuration(out TimeSpan delay);

    /// <summary>输入结束时启动尚未满一批的采样并返回实际剩余时长。</summary>
    TimeSpan DrainRemaining();

    /// <summary>
    /// 写入数据供后续处理。
    /// </summary>
    void Write(ReadOnlySpan<byte> pcm);
}
