# FluxMedia

FluxMedia 是基于 FFmpeg 的 C# 播放库，支持本地视频、网络直播与点播、音频输出和录制。应用可单独接入播放核心，也可使用 Avalonia 控件显示画面和添加自定义操作区。

## 安装

两个 NuGet 包均面向 `netstandard2.1`，当前发布版本为 **1.1.12**。

| 包 | 用途 |
| --- | --- |
| [FluxMedia.Playback](https://www.nuget.org/packages/FluxMedia.Playback/1.1.12) | 播放核心、音视频帧与录制 |
| [FluxMedia.Avalonia](https://www.nuget.org/packages/FluxMedia.Avalonia/1.1.12) | Avalonia 视频显示、播放控件和绑定层 |

## 主要功能

- 播放本地视频、HTTP(S) 点播、RTSP、RTMP 和 HLS 流。
- 点播支持 Seek、拖动预览和 0.1～10 倍速播放，倍速范围可在引擎启动时配置。直播的 Seek 和倍速请求由核心拒绝。
- 录制将源音视频压缩包重封装到文件。直播录制支持暂停预览时继续写入。
- `FluxPlayerView` 提供画面，`FluxPlayerControl` 提供基础播放命令、控制栏显隐和覆盖内容容器。按钮、布局和文案由应用定义。
- 自定义显示可直接消费核心视频帧。

## 项目结构

| 目录 | 当前用途 |
| --- | --- |
| `src/FluxMedia.Playback` | 播放核心、诊断及原生调用 |
| `src/FluxMedia.Avalonia` | 视频显示、基础操作与可自定义的 Avalonia 播放器控件 |
| `src/Shared` | 两个库共用的编译器标记源码 |
| `samples/FluxMedia.Avalonia.Sample` | 通过项目引用使用播放器的示例 |
| `licenses` | 打包引用的第三方许可证 |
| `FFmpeg` | Windows x64、Linux x64 和 Linux arm64 的 FFmpeg 原生库 |
| `docs` | 当前 API、架构、部署和诊断说明 |
| `Sample.mp4` | 示例视频素材 |

## 原生依赖

业务程序随各平台部署匹配 `FFmpeg.AutoGen 9.0.1.1` ABI 的 FFmpeg 9 原生库。应用可在所有发布包中统一使用 `FFmpeg/native`，Windows 包放对应的 DLL，Linux 包放对应的 SO。Linux 音频还需要系统提供 `libopenal.so.1`。NuGet 包包含托管程序集，原生 FFmpeg 由业务程序交付。[FFmpeg 部署说明](docs/ffmpeg-deployment.md)

## 基本使用

```csharp
using FluxMedia.Playback;

FluxEngine.Start(new FluxEngineOptions
{
    FFmpegPath = Path.Combine(AppContext.BaseDirectory, "FFmpeg", "native")
});

await using var player = FluxEngine.CreatePlayer();
await player.OpenAndPlayAsync("video.mp4");
if (player.CanSeek)
    await player.SeekAsync(TimeSpan.FromSeconds(30));
await player.StopAsync();
```

应用启动时先调用 `FluxEngine.Start`，成功后创建播放器。原生目录也可通过 `FLUXMEDIA_FFMPEG_ROOT` 提供。宿主退出时先释放播放器，再调用 `FluxEngine.ShutdownAsync`。

自定义界面使用 `Player.CanSeek`、`Player.CanChangeSpeed` 和异步命令。Avalonia 的属性通知、时间显示和双向绑定由 `PlayerBinding` 处理。

## 示例

Sample 使用 .NET 10 和 Avalonia 12.0.4，演示多路播放、自定义控制栏和录制。克隆后执行 `git lfs pull` 获取 Windows 原生库和 `Sample.mp4`。各平台的源码运行命令见 [Sample 说明](samples/FluxMedia.Avalonia.Sample/README.md)。

## 文档

- [API 使用](docs/api.md)
- [Avalonia 控件与自定义界面](docs/avalonia-controls.md)
- [架构](docs/architecture.md)
- [FFmpeg 部署与版本边界](docs/ffmpeg-deployment.md)
- [日志](docs/logging.md)
- [Seek 交互与权限](docs/seek-preview.md)
- [诊断](docs/diagnostics.md)
- [当前限制](docs/known-limitations.md)
- [版本记录](CHANGELOG.md)

## 许可证

项目许可证见 [LICENSE](LICENSE)，第三方说明见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)。
第三方许可证文本保存在 `licenses`，FFmpeg 原生库需按实际构建的许可证和配置处理。
