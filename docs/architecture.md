# 当前架构

公开创建入口为 `FluxEngine.CreatePlayer`。业务控制走 `Player`，原生线程、设备及会话为内部实现。

```mermaid
flowchart TD
    Engine[FluxEngine] --> Player[Player]
    Player --> Session[PlaybackSession]
    Session --> Seek[PlaybackSeekController]
    Session --> SeekFrame[PlaybackSeekFrame]
    Session --> Recording[PlaybackRecordingController]
    Session --> Pipeline[PlaybackPipeline]
    Pipeline --> Demux[FFmpegSharedDemuxer]
    Session --> Transport[PlaybackTransport]
    Transport --> Clock[PlaybackClock]
    Session --> Index[VideoFrameIndex]
    Clock --> Workers[视频与音频解码]
    Pipeline --> Workers
    Workers --> Pump[PlaybackFramePump]
    Pump --> Hub[PlaybackVideoFrameHub]
    Hub --> View[FluxPlayerView 或自定义消费者]
    Control[FluxPlayerControl] --> View
    Control --> Player
    Control --> Binding[PlayerBinding]
    Binding --> Player
```

`FluxPlayerControl` 组合显示层、基础命令和使用方提供的控制栏模板。它只借用外部 Player，
显隐、输入和错误提示留在 Avalonia 层，全屏由宿主响应请求。
Player 只提供核心状态、异步命令与普通事件；不承担 UI 线程派发、属性通知和时间文本。
Avalonia 的 Bindings/PlayerBinding 处理双向绑定与进度预览，控件通过 Presentation 暴露当前适配器。
适配器不参与解码或视频帧传递，卸载时解除订阅而不释放外部播放器。
诊断按需读取现有状态；播放不依赖诊断模型，不进行健康轮询或专用阶段统计。

## 公共媒体时钟

每个播放器只有一个 [PlaybackTransport](../src/FluxMedia.Playback/Internal/Sessions/PlaybackTransport.cs) 持有并修改公共时钟。状态机校验转换后，在同一把锁下更新时钟并发布 [PlaybackSnapshot](../src/FluxMedia.Playback/Internal/Sessions/PlaybackSnapshot.cs)。快照包含公开状态、内部阶段、播放意图、生效倍速、定位目标和帧代次。解码器通过 IPlaybackTimeline 读时间、等待变化、报告轨道进度。旧代通知不能改变新时间轴。
内部阶段区分空闲、正在定位、首帧准备、输入反压、运行、暂停和尾部排空。公开 Playing 表示播放请求已接受，准备阶段的公共时间仍冻结。控制等待检查快照身份，状态变更和取消都会唤醒等待者。
正常播放使用 `Stopwatch` 计算经过时间，暂停时冻结，换速时先按旧速结算。读取时钟不改变起点。点播从归一化媒体起点或本次定位目标计时，直播从首个可用时间戳计时。
同代首帧解码就绪后启动调度，点播按音频设备预算最多预留 200 毫秒。暂停时间不消耗预留。正常起播保留片头音频，视频等待自身 PTS。视频解码慢时，经过的秒数不会放行音频。
当音轨队列已阻塞读包、视频队列为空且视频线程正在等包时，解复用器报告输入反压。此时首批可输出的 PCM 会触发起播，让解复用器继续寻找视频包。视频先到末尾时可单独排空音轨。直播仅在源 PTS 自身跳变且偏离当前时间时重新设置起点。
音频就绪后按剩余设备延迟提前结束等待，超时后视频继续推进，晚到的音频不能回拨公共时钟。低延迟直播按队列压力追赶。

Windows 先准备首批 PCM 再启动 WaveOut，短片在输入结束时直接播放不足一批的尾音。Seek 会同时清空软件队列和设备队列。
Windows 后端使用 NAudio 的 WaveInterop 和 WaveOutBuffer。WinMM 归还缓冲块时触发事件，由注册等待调度一次短回调，检查并补充已归还的块。若线程池回调尚未执行，音频线程在查询设备水位或排空尾音时也会补交已归还的块。两处都在设备锁内检查 `InQueue`，避免重复提交。多路播放共享等待资源，无需每路长期占用线程池中的一个工作线程。重置、暂停、恢复、补充缓冲和关闭在同一把设备锁内串行执行。
设备初始化时根据音频采样率和解码块大小计算目标排队时长、写入水位和容量。Windows 在写入线程复用暂存数组，
根据提交的字节数与驱动播放位置的差值估算队列长度。每次等待只采样一次，发布诊断时计入本次新增的采样。
音频按滤镜输入的原始 PTS 和采样数检测断档，按时间基允许小幅舍入误差。断档时先排空旧滤镜，按新段起点和设备延迟等待写入，保留无声区间。定位和重叠处仅裁去无效的 PCM 前缀。

Linux 和 macOS 启动 OpenAL 时探测扩展。支持 `AL_SOFT_source_latency` 时同时查询源偏移和输出延迟。
缺少扩展时，按已处理缓冲和可用的字节偏移更新源进度。macOS 另在初始化时读取默认设备的 Core Audio 缓冲、
安全偏移和设备延迟作为估值。无法获得设备延迟时回退到 40 毫秒。外接音箱延迟可能未被驱动报告。
支持 `ALC_EXT_thread_local_context` 时按实例加锁并恢复调用线程原有的上下文，其他实现保留进程级锁。
各实例独立复用回收的 OpenAL 缓冲区，关闭音源时释放。

对支持 AggressiveOptimization 的运行时，视频解码的长循环在首帧前直接生成优化代码，避免在循环执行到一半时同步重新编译。

每条活动管线分别在后台线程上读包、解码视频、解码可用的音轨和交付画面。交付线程只保留一个待发布帧，慢订阅者不会阻塞解码。正常结束会排空末帧，取消时释放尚未交付的帧。媒体打开和取消的续体异步运行，调用方在打开后同步处理也不会占住读包线程。

[PlaybackWorkers](../src/FluxMedia.Playback/Internal/Pipeline/PlaybackWorkers.cs) 仅向空闲线程交接任务，无空闲线程时直接启动。空闲线程最多保留 30 秒，上限为逻辑处理器数乘以每路最多四个工作循环。引擎关闭会唤醒并退役空闲线程。上限不约束正在播放的路数。
本地文件在流探测后按每包估算时长与码率确定容量。队列累加包持续时间，缺失或异常时使用估计值，时间戳空洞不计作缓存。生效倍速调整预读目标，达到高水位后等到低水位才恢复。两轨交错不均时允许扩展预读，仍受包数和字节数上限保护。网络流沿用自身策略。
读包受阻时由任一轨出队、视频等待输入、控制变化、音频退役或取消唤醒。等待前核对通知版本，避免错过状态变化。

音频按公共时钟计算下一批采样的预计播放偏差。小幅持续偏差通过最多 1% 的采样数调整平滑修正。
设备启动前落后超过 40 毫秒，或正常播放时落后超过 100 毫秒，跳过已过期的采样，最后一块只裁掉过期部分，目标是将落后量收窄到约 10 毫秒。
当公共时间已经越过整段已提交音频的末尾，而设备仍有待播数据时，音频线程清除已过期的队列和输出映射，保留解码位置与输入连续性。下一块 PCM 重新对齐公共时间。起播预留、未播放和分段间静音不走此路径。严重卡顿后可能跳过一段过期音频。音频时钟快照仅供诊断。

音频工作器单独报错时，管线停止向该队列投包并允许视频无声播放，日志事件为 `AudioDisabled`。
管线每 250 毫秒检查受监测的设备调用。单次调用超过 2 秒时标记 `AudioDeviceStalled`，解除音轨反压。等待媒体包、等待起播和正常暂停不计入设备调用耗时。卡住的调用返回后才能释放它所持有的原生资源。
共享读包失败、不可逆换速提交失败及进程级原生崩溃不在该降级范围内。
暂停定位只允许当前代交付一帧。查找画面时若音频队列已满且视频确实在等包，解复用器与首帧调度在同一把时钟锁下决定是否切入纯预览。该代禁止播放不连续的音频。恢复时重建读取管线，由解码器按请求位置裁剪音频。如果容器把定位钳到目标之后的首个视频关键帧，则从源头顺序读取，以保留片头音频。这条回退路径有额外的打开与预滚成本。

本地末帧交付后，视频线程按帧时长等待公共时钟走完展示区间。暂停、变速、切代及取消均可唤醒等待。播放会话按进度订阅启动通知定时器，帧泵负责串行派发。定时器不推进媒体时间，也不依赖音频设备检查。

网络恢复在首次尝试前保存播放意图与起点。中间一次连接失败只清理失效管线，重试耗尽后才发布失败。支持定位的点播保持媒体时间，直播从新连接的时间戳建立起点。

## 源码职责目录

`FluxMedia.Playback` 根目录提供 `FluxEngine`、`Player` 和 `FFmpegLibraries` 公开入口。
内部实现按职责组织；目录与命名空间分别表达源码位置和类型身份。
独立类型以类型名分别存放；较大的私有辅助类型通过 `partial` 分文件，保留原有嵌套作用域。

会话的按需诊断投影集中在 [PlaybackSession.Diagnostics.cs](../src/FluxMedia.Playback/Diagnostics/PlaybackSession.Diagnostics.cs)。
解复用器的录制借用关系与预录包缓存集中在 [FFmpegSharedDemuxer.Recording.cs](../src/FluxMedia.Playback/Internal/Demuxing/FFmpegSharedDemuxer.Recording.cs)；录制控制器持有录制器，写入线程负责容器收尾。
两者均为原类型的 `partial` 文件。诊断部分只读取正常播放已有的事实，不维护控制状态。

| 目录 | 职责 |
| --- | --- |
| [Sessions](../src/FluxMedia.Playback/Internal/Sessions) | 会话生命周期、状态转换、控制协调和位置通知 |
| [Pipeline](../src/FluxMedia.Playback/Internal/Pipeline) | 一代播放管线的任务、资源与回调 |
| [Demuxing](../src/FluxMedia.Playback/Internal/Demuxing) | 打开参数、媒体信息、流描述与解复用 |
| [Packets](../src/FluxMedia.Playback/Internal/Packets) | 压缩包租约、队列与读取 |
| [Decoding](../src/FluxMedia.Playback/Internal/Decoding) | 音视频解码工作器 |
| [Timing](../src/FluxMedia.Playback/Internal/Timing) | 音视频同步、呈现节奏、音频时间线和倍速策略 |
| [Video](../src/FluxMedia.Playback/Internal/Video) | 视频帧池、帧泵和公开帧分发 |
| [Seeking](../src/FluxMedia.Playback/Internal/Seeking) | Seek 合并、重同步与本代首帧等待 |
| [Recording](../src/FluxMedia.Playback/Internal/Recording) | 录制控制与压缩包重封装 |
| [Audio](../src/FluxMedia.Playback/Internal/Audio) | 音频设备和变速滤镜 |
| [FFmpeg/Native](../src/FluxMedia.Playback/Internal/FFmpeg/Native) | 原生库加载、初始化与 FFmpeg 错误转换 |
| [Hardware](../src/FluxMedia.Playback/Internal/Hardware) | 硬件视频上下文 |
| [Diagnostics](../src/FluxMedia.Playback/Diagnostics) | 按需读取已有事实，存放诊断模型与查询实现 |

配置与公开业务数据分别位于 `Configuration`、`Models`；诊断类型与读取实现统一位于同级 `Diagnostics`。日志直接使用 LogConverge.Sharp。
Avalonia 显示位于独立的 `FluxMedia.Avalonia` 项目，自定义 UI 可直接使用核心帧输出。

媒体源规则集中在 `Demuxing/MediaSourcePolicy`：公开字符串入口调用地址解析，
会话在打开前统一校验媒体类型、协议、主机与文件存在性。
`PlaybackFFmpegOptions` 按协议生成参数，诊断部分按需从同一生成规则读取配置说明。
网络打开与读取直接采用 Network.OpenTimeout / ReadTimeout；FFmpeg 原生退避上限和核心重试间隔分别由 FFmpegReconnectDelayMax、ReconnectDelay 管理。
Seek 能力和倍速范围分别由 `PlaybackTimingPolicy`、`PlaybackRatePolicy` 维护。
基础时序由 `PlaybackTimingPolicy` 在流信息就绪后确定，HLS 默认使用时间戳调度，结果保存在解复用器中，
再通过管线的工作上下文交给视频 Worker，避免读取和呈现各自判定媒体模式。

解码工作器通过 `PlaybackWorkerContext` 共享媒体信息及实时控制入口，
通过 `FFmpegPacketInput` 接收流参数、包读取器和代次；音视频专用回调分别组织。
这些依赖对象在每代管线启动时创建，资源仍由管线管理。
视频调度以公共媒体时间、帧时长和生效倍速作出等待、交付或丢弃的决定。等待由解码工作线程执行，
不读取音频诊断。音频解码工作器负责送包、取帧、滤镜和倍速提交。[AudioRenderer](../src/FluxMedia.Playback/Internal/Audio/AudioRenderer.cs) 在该线程处理设备控制、写入、漂移校正、尾部排空和可听时间估算。控制线程只发布意图并唤醒工作器。

视频工作器负责打开解码器、送包取帧、同步代次与可取消等待。[VideoFrameSelector](../src/FluxMedia.Playback/Internal/Decoding/VideoFrameSelector.cs) 负责预滚、相邻 PTS 选帧和片尾候选帧。[VideoFrameOutput](../src/FluxMedia.Playback/Internal/Decoding/VideoFrameOutput.cs) 负责硬件下载、共享纹理、BGRA 转换和延迟输出。在切换代次时同时清除候选帧和延迟帧。本地播放在首帧交付且队列有后续输入时，保留一幅原生画面等待下一帧，用相邻 PTS 判断覆盖区间是否已过。首帧、直播和队列缺包时不主动引入前瞻。遇到时间戳缺失或到达片尾时回退到估算帧长。等待长间隔时由时间线变更主动唤醒。

硬件解码器已经启用后，送包、取帧或下载失败会结束该管线。Auto 在支持定位的文件或直播中尝试一次软解重建。点播沿用公共时间，直播重新接入。后续重建继续使用软解，重新打开媒体后再按配置选择硬件。RequireHardware 不会自动切换到软解。
原生资源由本次运行持有并在外层 finally 中统一清理；不为了观测维护局部计数或阶段计时。

## 生命周期

每代管线只运行一次，独占解复用器、解码器、设备、取消信号和输入帧队列。
打开、重播、Seek 重建和网络恢复共用管线创建与退役流程。
停止先取消请求并等待线程退出，再释放原生对象；引擎关闭等待播放器释放。
改变管线的操作共用会话异步锁，旧管线通知不会修改新管线状态。
管线持续观察解复用、解码及帧泵任务，独立音频故障可降级，其他不可恢复的管线故障会取消其余任务。
正常结束时先排空解码数据，再完成帧泵，等待尾帧和尾音结束。每个异步读取者独立拥有一个容量为一的租约通道。

音频线程在调用设备之前复制流参数。设备停止和释放都由该线程执行，仍由原有设备看门狗监测。设备调用超时后，管线可回收共享读包队列和流描述。未返回的原生调用不能安全强制终止，`PlaybackAudioLifetime` 记录其退出，并让同一播放器在等待期间新建的管线仅播放视频。调用返回后，下次重建可重新打开音频设备。时长已知时，会话在发布 Completed 前将位置更新到总时长。
音视频工作器通过任务和操作结果传递错误；重连直接读取原生读取失败状态，不读取诊断字符串。
释放阶段逐项执行清理并汇总异常，单项失败不跳过其余资源。
退役返回清理结果，由命令层完成状态迁移后反馈异常，避免停留在过渡状态。

## Seek 与画面

权限独立于输出时序选项，核心会话和解复用入口均进行检查。
请求只保留一组最新待执行目标，执行中的目标不被排队请求覆盖。
正常定位由现有解复用器执行，失败或 EOF 后才重建，不再改写压缩包队列进行定位。

数据包标记原生读取代次，解码器据此丢弃旧包并保留新位置首包。
VideoFrameEpoch 在跳转开始或管线退役时失效，帧泵、公开读取和显示前都会检查。
PlaybackSeekFrame 只接收本代首帧。会话按帧代次读取预滚解码进展，决定是否继续等待首帧。
目标首帧直接用于预览，再恢复常规音视频调度。
待处理 Seek 可通过 FFmpeg 中断回调结束读包等待；打开和原生定位阶段不启用该条件。
主动中断不计为网络超时，协议无法继续定位时沿用管线重建路径。
Seek 实际位置来自本代首个有效输出帧，原生定位完成只表示请求已执行。

## 输出与录制

VideoFrame.Retain 保留帧租约，消费方负责释放。异步显示前可再次检查 IsCurrent。
TimelineId 关联核心回调和显示提交；显示提交不等于物理屏幕扫描时刻。
播放和逐帧索引共用软解并发额度，启动时按进程可用逻辑处理器数减一计算，至少允许一路。额度只覆盖 FFmpeg 视频软解的送包和取帧调用，硬解、读包、等待时钟和应用回调不占用额度。FFmpeg 内部线程数不受这个额度直接限制。

普通播放先解码、预滚和按公共时钟调度，再查询本路是否需要生成显示帧。逐个查询已挂载显示端的需求。没有显示端、全部隐藏或所有显示端都还在处理前一帧时，如果没有公开视频帧订阅和异步读者，就跳过转换。未转换的帧只按时间线版本和解码序号更新诊断位置，不唤醒帧泵。较晚交付的旧画面不能回写更早的序号。进度订阅通过原有通知定时器触发，不能替换排队的画面。解码线程最多保留一个待转换的原始帧引用，暂停和片尾补交，Seek 换代后丢弃。首帧和定位目标始终走完整转换。录制仍消费原始压缩包。

Avalonia 按刷新回调安排 CPU 和 GPU 提交。每个呈现器最多允许两张不同纹理等待合成完成，同一纹理始终遵循原有互斥键交接。缓存淘汰跳过在用图像，销毁呈现器前等待全部提交完成。慢速显示端只影响本路的显示需求，不阻塞音频和解码时钟。

不同播放器按实际 BGRA 缓冲长度复用数组，最多缓存 32 个空闲数组，合计不超过 96 MiB。引擎关闭时清空缓存，旧租约晚到归还也不会进入新缓存。D3D11 输入视图按当前纹理和切片复用。每个视频处理器最多缓存 4 张空闲输出纹理，第一张以外的纹理按宽 × 高 × 4 估算，共享 128 MiB 额度。纹理始终属于原设备。这些额度只约束空闲缓存，使用中的帧和设备内部资源另计。

Windows 可使用 D3D11 共享纹理与 CPU 位图显示。Linux 采用 CPU 位图显示，视频解码根据 VAAPI 可用性选择硬解或软解。音频由 Windows NAudio 或 Linux、macOS OpenAL 输出。
录制复用源压缩包，控制器持有录制器。点播使用播放工作器已消费的数据包。直播在解复用阶段直接投包，暂停预览时继续录制。
停止录制先解除投包关联，再异步等待写入线程排空、封装和释放。
队列满、包复制或容器写入失败会终止本次录制，最终结果保留失败；失败实例释放后可重新开始。
录制终态通过控制器转发到 Player.PlaybackChanged，不依赖诊断查询或播放进度；通知在写入线程之外执行。
接受停止前允许取消，开始收尾后以最终封装结果为准。
录制分别判断封装、关闭和有效数据，文件信息查询不参与判定录制成败。

## 日志与依赖

播放引擎与播放控件共用 FluxMedia 自己的 LogConverge 实例，在 FluxEngine.Start 初始化，由日志包管理输出和进程退出清理。
FFmpegLibraries 从绑定常量生成平台库名。目录检查确认文件齐全，引擎启动时加载并校验实际 ABI。
任意主版本支持尚未实现，直接原生结构布局仍是限制，见 [部署说明](ffmpeg-deployment.md)。
Shared 中的 IsExternalInit 是 netstandard2.1 的 record/init 编译标记，不是业务兼容层。

诊断能力和空值约定见 [诊断边界](diagnostics.md)。

诊断查询校验读取前后的既有媒体和管线身份，切换中无法稳定读取时返回 null；不新增观测代次或命令锁等待。
