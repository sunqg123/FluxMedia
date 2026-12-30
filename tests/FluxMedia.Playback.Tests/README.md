# 播放回归测试

在仓库根目录使用 .NET 10 运行 `dotnet run -c Release --project tests/FluxMedia.Playback.Tests`。
默认使用仓库的 Windows x64 FFmpeg。其他环境可在命令后追加 `-- <原生库目录> <ffmpeg可执行文件>`，命令行需提供 libx264、AAC 和 lavfi。
测试会生成临时素材，在退出时清理。遇到第一个断言失败时返回非零退出码。

覆盖公共时钟、100 fps 正反向定位和画面比对、变帧率、1000 fps 短视频、并发步进、暂停、变速、录制、多个播放器和音轨失败。
同步测试使用可控时钟检查首帧未就绪时不会因等待过久而提前起播，并检查设备预留上限、代次隔离、直播时间起点与采样裁剪。还会生成片头音频长达 6 秒的 MKV，检查读包反压、首帧前的公共进度、零点预览、暂停及播放中跳转。另测长音频尾段恢复、纯视频末帧时长、低帧率进度、停止后能力、取消请求、拖动合并、进行中的定位与精确请求交接、精确定位诊断保留和变帧率区间。Windows 上另测 WaveOut 清空队列和短尾音。
有可用音频设备时，恢复播放后连续采集 12 个诊断样本，平均绝对偏差须低于 95 毫秒，并检查播放中多次前后定位。
测试使用静音 AAC 和驱动位置，未测量扬声器到屏幕的物理延迟。
测试会故意把一份临时素材的音轨编码标记为 A_XXX，FFmpeg 输出该轨道不受支持的警告符合预期。

音轨偏移测试使用第一包约在 1.139 秒的 AAC 音轨，分别从帧 30、0 和 27 恢复，检查 12 次采样的平均绝对偏差低于 70 毫秒。
另测分批索引、跨播放器并发读取、文件变更失效与完整索引复用。

测试还会检查 BGRA 租约引用计数、缓冲复用、空闲容量上限和引擎关闭后的延迟归还。设定进程环境变量 `DOTNET_PROCESSOR_COUNT=2` 可验证软解并发额度降至 1 时的播放和索引操作。

## 连续播放

将 `FLUXMEDIA_ENDURANCE` 设为超过 30 分钟且包含连续音轨、画面的文件路径，执行上面的命令。需要可用的音频设备，音量静音。下面的 PowerShell 示例使用 31 分钟的 30 fps 测试视频。

```powershell
$env:FLUXMEDIA_ENDURANCE = Join-Path $PWD 'artifacts/endurance-31m.mp4'
New-Item -ItemType Directory -Path artifacts -Force | Out-Null
& ./FFmpeg/win-x64/native/ffmpeg.exe -n -v error -f lavfi -i 'testsrc2=size=320x180:rate=30:duration=1860' -f lavfi -i 'anullsrc=r=48000:cl=stereo:d=1860' -c:v libx264 -preset ultrafast -bf 0 -c:a aac $env:FLUXMEDIA_ENDURANCE
try { dotnet run -c Release --project tests/FluxMedia.Playback.Tests }
finally { Remove-Item Env:FLUXMEDIA_ENDURANCE }
```

维持 1 倍速，连续播放 30 分钟，每 200 毫秒采集视频 PTS 和音频估算值，用公共进度与真实经过时间检查播放速度。启动 500 毫秒后不得缺少音频样本。延用一分钟压测的平均与峰值门槛，每分钟输出累计统计、工作集、私有内存、线程和句柄数。另检查进度误差、最长帧间隔及时间戳回退。日志中的音画偏差仅代表核心输出和设备估算位置的差值。

## 可选压测

- 设置环境变量 `FLUXMEDIA_STRESS=1` 后运行同一命令，单独执行一分钟三播放器测试。需要可用音频设备。
  一路连续播放，另两路各进行 60 次非顺序定位及暂停恢复。平均偏差须低于 70 毫秒，单次最大偏差须低于 150 毫秒。
- 在 Windows 上，可将 `FLUXMEDIA_TEST_OPENAL` 设为本地可信的 OpenAL Soft 动态库绝对路径，`ALSOFT_DRIVERS` 设为 `null`，
  在常规回归前额外验证四个 OpenAL 实例同时运行时的源延迟扩展、线程上下文、暂停和重新起播。
  只在测试进程内映射动态库。系统 OpenAL、Core Audio 和真实的 Linux 声音服务需在相应系统验证。
