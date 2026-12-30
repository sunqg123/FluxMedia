# 诊断边界

`FluxMedia.Playback/Diagnostics` 与 `Internal` 同级，包含诊断模型、Player 查询入口及按需投影实现。
队列在查询时生成状态快照。诊断不提交控制命令，不保存历史队列或写入健康日志。
FFmpeg 参数描述只在诊断侧缓存最近一次媒体和配置的结果；身份不变时复用，查询新媒体或新配置时替换，不在打开或解码路径维护缓存。

## 保留的数据

| 模型 | 内容 |
| --- | --- |
| PlaybackDiagnosticInfo | 本次读取的状态、媒体、配置、位置、缓冲、音频时钟和倍速请求结果 |
| PlaybackNetworkDiagnosticInfo | 重连配置、当前读取任务状态和读取错误 |
| PlaybackSeekDiagnosticInfo | 执行路径、合并数量，以及控制策略需要的定位和首帧耗时 |
| PlaybackRecordingDiagnosticInfo | 实际录制结果、成功写入包数及本次查询的文件属性 |
| PlaybackHealthDiagnosticInfo | 已确认的播放失败及可读取的缓冲信息，不进行健康轮询 |

没有数据来源的计数、阶段耗时和硬解执行详情字段已删除；同时删除 Lifecycle、Trace 及其专用类型。
录制开始/结束墙钟、录制时长、累计网络尝试次数、Seek 阶段轨迹不再提供。
保留成员中的 null 表示当前事实不可读取，不代表 0、false、正常或软件解码。
`HardwareAccelerationRequested` 只表示配置意图；`Health.IsHealthy` 只在已进入 Failed 时为 false，其他情况不作健康判定。
音频时钟不可用时，不以时钟的缺省缓冲值表示设备已清空。

## 查询一致性

查询先捕获现有的管线、媒体、配置、操作生命周期和同步请求，再校验读取前后的身份。
管线还会核对自身创建时的来源和配置。诊断不增加专用代次，不等待播放命令锁。
打开或停止期间直接返回 null；读取中检测到变化最多重读一次，仍无法稳定读取则返回 null。
每次成功查询的数据属于同一媒体上下文；它不是所有工作线程数值在同一瞬间的事务快照，也不保证多次独立查询之间无状态变化。

`GetDiagnosticInfo()`、`GetRecordingDiagnosticInfo()` 和 `Player.Recording` 均可能为 null。
`PlaybackDiagnosticInfo.State` 与本次快照一起读取；显示快照时应使用它，避免再读取后续时刻的 Player.State。
`IsSpeedChangePending` 与本次倍速结果一起读取，界面无需解析状态字符串或再次查询播放器。

```csharp
var diagnostic = player.GetDiagnosticInfo();
if (diagnostic is not null)
{
    Console.WriteLine(diagnostic.State);
}
```

录制文件属性仅在显式查询时读取；文件读取失败时属性为空，不影响录制结果。
文件系统可能被其他进程修改，文件属性表示读取时所见的路径状态。
PlayerBinding 的 RecordingState 和 IsRecording 按实际变化通知；Recording 在媒体、录制状态或媒体切换的诊断可用性变化时通知。
录制中的包数、文件大小和错误可能在状态不变时更新，持续显示这些数据应由使用方按需调用 GetRecordingDiagnosticInfo；音量和倍速操作不触发录制诊断刷新。
普通和精确定位都保留最近一次实际执行的 LastSeek。首帧确认时同时记录 ActualPosition、FirstFrameTimelineId 和 FirstFrameSequence。未命中时三者均为空。FirstUiFrameElapsed 沿用原字段名，计至核心确认目标帧，不含应用回调耗时和实际合成时间。跳转和队列等待耗时来自单调时钟。

AudioRetiredFor 表示本播放器隔离音频调用后仍在等待退出的时长。没有待退出调用时为 null。FluxEngine.PendingAudioRetirements 是进程内正在等待退出的设备工作器总数，含已关闭播放器。持续不归零时应检查音频驱动和设备状态。

公共进度通过 Player.Position 读取。VideoCurrentTime 是当前代视频调度到的 PTS，首帧前可以为空。隐藏时它也可来自未转换的帧。AudioCurrentTime 是设备可听位置估算值。二者之差不能代表扬声器和屏幕间的物理延迟。

Health.VideoPackets 和 Health.AudioPackets 分别提供压缩包数量、字节数、缓存时长、水位和完成状态。SinceLastRead 表示自解码线程上次取包以来经过的时间。CurrentWriteWait 与 TotalWriteWait 分别记录当前和累计受阻写入时长。WaitReason 描述进入等待时的条件，区分预读限流、硬容量、暂停和首帧准备。正常预读限流和暂停都可能影响队列状态，不能只根据单个数值判定设备故障。

## API 调整

删除不再提供的字段和生命周期/轨迹类型，不保留兼容转发；调用方需要同步修改旧字段访问和空值处理。
业务结果继续使用操作返回值、Player.State、RecordingState 和 Faulted，不以诊断缺省值决定播放行为。
Avalonia 的渲染诊断由显示控件单独提供，不进入播放核心，也不作为核心同步时钟。
