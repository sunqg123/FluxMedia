# FluxMedia

FluxMedia 是面向 .NET 桌面应用的视频播放库。它用 FFmpeg 读取本地视频和网络流，提供独立的播放内核和 Avalonia 显示控件。可以用它搭建多路监看界面，也可以暂停高速相机的视频，沿进度条逐帧检查画面。

[运行示例](#运行示例) · [接入应用](#接入应用) · [精确定位与逐帧浏览](#精确定位与逐帧浏览) · [原生依赖](#原生依赖) · [测试与诊断](#测试与诊断)

| 组件 | 用途 | 目标框架 |
| --- | --- | --- |
| [FluxMedia.Playback](src/FluxMedia.Playback/) | 播放控制、音视频同步、帧读取、定位和录制 | .NET Standard 2.1 |
| [FluxMedia.Avalonia](src/FluxMedia.Avalonia/) | 画面显示、播放器绑定和自定义控制栏 | .NET Standard 2.1，Avalonia 11 / 12 |
| [Avalonia 示例](samples/FluxMedia.Avalonia.Sample/) | 多路播放、单路放大、进度条拖动和逐帧分析 | .NET 10，Avalonia 12 |

## 运行示例

准备 .NET 10 SDK 和 Git LFS。在仓库根目录执行以下命令。Windows x64 示例会自动查找仓库中的 FFmpeg 动态库，其他平台请先配置[原生依赖](#原生依赖)。

```sh
git lfs pull
dotnet build FluxMedia.slnx -c Release
dotnet run --project samples/FluxMedia.Avalonia.Sample -c Release
```

打开根目录的 `Sample.mp4`，或输入自己的 RTSP 地址。示例支持在多个播放区域分别打开同一地址，也可以放大其中一路再返回网格。每一路有自己的播放器、进度和音量状态。

要检查高速视频，打开本地文件并选择 **逐帧分析**。进度条会切换到帧号刻度。

- 直接拖动可跳到目标帧。勾选 **拖动时逐帧显示** 后，拖动跨过多帧时会依次提交中间画面，反向拖动也适用。
- **逐帧播放** 会按顺序展示画面。等待中间帧显示会增加到达远处目标的时间，可用 **取消** 中止。

## 接入应用

使用已发布的包时，按应用类型选择安装命令。Avalonia 包会引入播放内核。

```sh
# 自己处理视频帧
dotnet add package FluxMedia.Playback

# 使用 Avalonia 显示控件
dotnet add package FluxMedia.Avalonia
```

本文描述当前仓库源码。若已安装的包没有下文的逐帧接口，可像示例项目一样直接引用仓库中的项目。两种接入方式都需要部署与绑定匹配的 FFmpeg 共享库。

### 用控制台定位首帧

下面的程序接收两个参数，分别是 FFmpeg 动态库所在目录和本地视频路径。它定位到第一个画面并输出实际时间戳，不需要创建窗口。

```csharp
using System;
using System.IO;
using FluxMedia.Playback;

if (args.Length != 2)
    throw new ArgumentException("请传入 FFmpeg 动态库目录和本地视频路径。");

var nativeDirectory = Path.GetFullPath(args[0]);
if (!FFmpegLibraries.IsAvailable(nativeDirectory))
    throw new DirectoryNotFoundException($"FFmpeg 动态库不完整，检查 {nativeDirectory}");

FluxEngine.Start(new FluxEngineOptions { FFmpegPath = nativeDirectory });
try
{
    await using var player = FluxEngine.CreatePlayer();
    await player.OpenAsync(Path.GetFullPath(args[1]));

    var result = await player.SeekFrameAsync(0);
    if (!result.IsSuccess)
        throw new InvalidOperationException(result.Message);

    var seek = player.GetDiagnosticInfo()?.LastSeek;
    Console.WriteLine($"帧号 {player.CurrentFrameIndex}，时间戳 {seek?.ActualPosition}");
}
finally
{
    await FluxEngine.ShutdownAsync();
}
```

在长时间运行的应用中，启动时初始化一次 `FluxEngine`，每个播放区域创建一个 `Player`。移除播放区域时调用 `DisposeAsync()`，应用退出时再关闭引擎。播放器事件可能来自后台线程，更新界面前要切换到 UI 线程。事件内停止或退出请使用异步接口，避免同步等待当前回调结束。

### 在 Avalonia 显示画面

在视图中绑定由应用持有的 `Player` 属性。只需要画面时使用 `FluxPlayerView`。

```xml
<flux:FluxPlayerView
    xmlns:flux="clr-namespace:FluxMedia.Avalonia;assembly=FluxMedia.Avalonia"
    Player="{Binding Player}"
    Stretch="Uniform" />
```

绑定后调用 `await Player.OpenAndPlayAsync(source)` 开始播放。需要自定义进度条、按钮或叠加内容时，可使用 [FluxPlayerControl 和控制栏模板](docs/avalonia-controls.md)。解除控件绑定不会释放应用持有的播放器。

### 选择播放方式

| 需求 | 接口或行为 |
| --- | --- |
| 打开文件或网络流 | `OpenAsync` 仅读取媒体，`OpenAndPlayAsync` 直接播放。网络输入支持 RTSP、RTMP、HTTP 和 HTTPS，HLS 使用 HTTP(S) 地址 |
| 暂停、恢复、停止 | `PauseAsync`、`ResumeAsync`、`StopAsync` |
| 调整音量和速度 | `SetVolumeAsync`、`SetMutedAsync`、`SetSpeedAsync`。直播源不支持倍速 |
| 获取画面 | 订阅 `VideoFrameReady` 或使用 `ReadVideoFramesAsync()`。各异步读者独立接收最新画面，慢读者可能跳帧 |
| 录制视频 | `StartRecordingAsync`、`StopRecordingAsync`。将源数据包重封装到输出文件，容器需要支持源编码，界面叠加内容不会录入 |

对返回 `PlaybackResult` 的调用，请检查 `IsSuccess` 和 `Message`。打开失败等操作还可能抛出异常。需要在回调返回或异步枚举进入下一次迭代后继续使用画面时，调用 `Retain()` 并在用完后释放租约。切源或定位后，显示前检查 `IsCurrent`。

## 精确定位与逐帧浏览

普通播放时，先用 `CanSeek` 判断能否拖动。逐帧分析适用于可定位的本地视频，可通过 `CanStepFrames` 判断。未知时长的直播流不提供时间定位。

| 操作 | 调用 | 定位后的行为 |
| --- | --- | --- |
| 拖动普通进度条 | `SeekAsync(position)` | 连续请求可以合并，按当前播放或暂停状态继续 |
| 观察指定时刻 | `SeekExactAsync(position)` | 按实际时间戳选择覆盖目标时刻的画面并暂停 |
| 定位指定帧 | `SeekFrameAsync(index)` | 按从 0 开始的显示帧号定位并暂停 |
| 前后移动一帧 | `PreviousFrameAsync()`、`NextFrameAsync()` | 到达边界后继续向外移动会返回失败并保持原位 |

以从零开始、恰好 100 帧的 100 fps 文件为例，进度条的帧号范围是 **0–99**。第 50 号帧从 500 ms 开始，定位到 505 ms 仍会选中这张画面。变帧率文件应使用帧索引和实际时间戳，不能只按平均帧率换算。

首次按帧定位会自动准备索引。也可以提前调用 `PrepareFrameIndexAsync()`，再通过 `TotalFrames` 和 `CurrentFrameIndex` 更新进度条。普通播放无需预先扫描完整文件。

**定位完成和画面显示是两个时点。** 内核接收目标帧后即可完成定位。如果希望拖动时依次显示每一帧，应从 `LastSeek` 取得目标帧的时间线、序号和时间戳，等待 `FluxPlayerView.WaitForFrameAsync` 确认控件提交，再发出下一次请求。提交成功不保证物理屏幕已经刷新。

[查看进度条实现](samples/FluxMedia.Avalonia.Sample/ViewModels/PlayerItemViewModel.Frames.cs) · [定位语义与边界](docs/seek-preview.md)

## 原生依赖

NuGet 包只提供托管组件。应用必须部署与进程架构、操作系统和 `FFmpeg.AutoGen` 绑定 ABI 匹配的共享库。把 `FluxEngineOptions.FFmpegPath` 指向共享库所在目录。仅安装 `ffmpeg` 命令行工具无法保证这些库可用。

| 平台 | 仓库中的原生库目录 | 音频与部署 |
| --- | --- | --- |
| Windows x64 | `FFmpeg/win-x64/native` | 使用 Windows 音频设备，拉取 Git LFS 文件后再启动 |
| Linux x64 | `FFmpeg/linux-x64` | 音频需要 `libopenal.so.1` |
| Linux arm64 | `FFmpeg/linux-arm64` | 需要匹配架构的 OpenAL 和桌面依赖 |
| macOS | 自行提供匹配的动态库 | 需在目标设备验证 FFmpeg 和音频输出 |

例如，在 Linux x64 上从仓库根目录启动示例时，可先执行 `export FLUXMEDIA_FFMPEG_ROOT="$PWD/FFmpeg/linux-x64"`。这是示例程序读取的环境变量。业务程序可直接设置 `FFmpegPath`。

启动前可用 `FFmpegLibraries.RequiredFileNames` 检查文件名。启动时引擎还会验证实际加载的库版本。具体要求见 [FFmpeg 部署指南](docs/ffmpeg-deployment.md)。

## 测试与诊断

每个播放器使用自己的单调时钟调度音频和视频。音频设备报告的进度用于校正偏差。设备不可用时，视频仍可继续。多个播放器同时打开相同地址时，各自的时钟独立，跨播放器没有逐帧同步保证。

- **定位不准时**，先看 `player.GetDiagnosticInfo()?.LastSeek` 的请求时间、命中时间和首帧标识，再检查控件收到的画面。
- **隐藏后仍有开销时**，检查是否仍有其他可见控件、帧事件订阅者或异步读者。隐藏窗口不会自动暂停媒体。
- **声音中断时**，检查音频输出状态和设备延迟。若 `FluxEngine.PendingAudioRetirements` 长时间不归零，检查是否有设备调用尚未退出。

在仓库根目录运行播放回归测试。Windows x64 默认使用仓库中的 FFmpeg，其他平台的参数见[播放测试说明](tests/FluxMedia.Playback.Tests/README.md)。

```sh
dotnet run -c Release --project tests/FluxMedia.Playback.Tests
```

[多路显示测试](tests/FluxMedia.Avalonia.Tests/README.md) 在 Windows 桌面会话中检查软解、自动硬件加速、隐藏、恢复和定位。两组测试均为独立的可执行项目，构建解决方案不会自动运行它们。

## 参考资料

[播放 API](docs/api.md) · [内核架构](docs/architecture.md) · [诊断字段](docs/diagnostics.md) · [日志配置](docs/logging.md) · [当前限制](docs/known-limitations.md) · [变更记录](CHANGELOG.md)

当前播放要求视频轨，使用首路视频和音频。纯音频播放、字幕、手动选轨和 DRM 暂未提供。

## 许可

FluxMedia 源码采用 [MIT 许可证](LICENSE)。随应用分发 FFmpeg 和其他依赖时，请查看[第三方声明](THIRD-PARTY-NOTICES.txt)及所用原生库的许可文件。
