# FFmpeg 原生库部署与版本切换

FluxMedia 1.1.13 使用 `FFmpeg.AutoGen 9.0.1.1`。NuGet 包不分发 FFmpeg 原生库，应用需要部署匹配该 ABI、操作系统和进程架构的共享库。

## 业务程序发布

可以为各平台分别发布业务程序，并把对应的六个共享库统一放在产物的 `FFmpeg/native` 目录。所有平台使用同一段初始化代码：

```csharp
FluxEngine.Start(new FluxEngineOptions
{
    FFmpegPath = Path.Combine(AppContext.BaseDirectory, "FFmpeg", "native")
});
```

| 发布目标 | 仓库原生库来源 | 系统依赖 |
| --- | --- | --- |
| Windows x64 | `FFmpeg/win-x64/native/` | 使用 Windows 音频设备 |
| Linux x64 | `FFmpeg/linux-x64/` | 音频依赖 `libopenal.so.1`，Avalonia 窗口依赖桌面系统库 |
| Linux arm64 | `FFmpeg/linux-arm64/` | 音频依赖 `libopenal.so.1`，播放器实机验证范围见 [当前限制](known-limitations.md) |

当前绑定加载 `avutil`、`swresample`、`swscale`、`avcodec`、`avformat` 和 `avfilter`。应用可从 `FFmpegLibraries.RequiredFileNames` 读取当前平台的确切文件名。播放无需 `ffmpeg` 或 `ffprobe` 命令行程序。

Linux 可使用 VAAPI 的系统库和驱动启用视频硬解。默认自动模式下，VAAPI 不可用时回退到软件解码。原生库路径也可以由部署环境通过 `FLUXMEDIA_FFMPEG_ROOT` 设置。

## 目录选择规则

1. 检查 `FluxEngineOptions.FFmpegPath` 显式指定的完整库目录。
2. 未指定、目录不存在或所需文件不完整时，检查 `FLUXMEDIA_FFMPEG_ROOT`。
3. 两者都不可用时 `FluxEngine.Start` 直接抛出异常，错误包含配置目录与所需文件名。

只保留这两个来源，不再支持附加目录、默认运行目录扫描或通配符找库。
目录内必须包含当前平台和绑定所需的完整库集合，不从多个目录拼接依赖。
开始加载后遇到错误直接抛出异常，不切换目录。当前进程加载过原生库后，更换目录需重启进程。

直接运行 Sample 工程时，Sample 先检查环境变量，再向父目录查找 `FFmpeg/<RID>/native`，最后将找到的目录传入核心。仓库里的 Linux 共享库位于 `FFmpeg/<RID>/`，源码运行时需要显式指定该目录。Windows DLL 通过 Git LFS 获取。具体命令见 [Sample 说明](../samples/FluxMedia.Avalonia.Sample/README.md)。

## 统一维护位置

- `src/FluxMedia.Playback/FFmpegLibraries.cs`：ABI 主版本、平台命名规则、目录检查和实际版本校验。
- `Directory.Build.props` 的 `FFmpegAutoGenVersion`：所有项目共享的绑定包版本。

库的 ABI 主版本直接来自所选 AutoGen 包的 `LIB*_VERSION_MAJOR` 常量，
不再在代码中维护 avcodec-62/63 等数字列表。升级对应绑定后，文件名自动随 ABI 更新。

```csharp
using FluxMedia.Playback;

var binding = FFmpegLibraries.BindingVersion;
var names = FFmpegLibraries.RequiredFileNames;
var complete = FFmpegLibraries.IsAvailable(nativeDirectory);
```

`IsAvailable` 只检查与当前绑定匹配的完整文件集合，不加载原生代码，
不检查架构、导出函数或文件内容；初始化时再加载并核对实际 ABI。
BindingVersion 返回实际引用的绑定程序集版本；初始化日志同时记录绑定版本、原生版本和目录。
因此示例可以在引擎启动前调用，缺少一个依赖的目录不会被选中。

## 为什么仍要文件名

AutoGen 本身根据逻辑库名、ABI 主版本与平台规则构造动态库文件名。
本项目按相同约定生成名称，不通过重命名 DLL 或扫描后选择任意最高版本来绕过 ABI。
仅仅发现一个 DLL 文件，不能证明其中的结构布局与当前 C# 绑定匹配。

Windows 使用 `{name}-{major}.dll`，Linux 使用 `lib{name}.so.{major}`，
macOS 使用 `lib{name}.{major}.dylib`。Unix 部署需要保留对应 ABI 名称的常规符号链接。
原生库加载统一来自选中的同一个目录，避免从多个目录拼出依赖集合。

依据：[AutoGen 的原生函数解析器](https://github.com/Ruslan-B/FFmpeg.AutoGen/blob/master/FFmpeg.AutoGen/FunctionResolverBase.cs)
及 [生成的 ABI 版本表](https://github.com/Ruslan-B/FFmpeg.AutoGen/blob/master/FFmpeg.AutoGen/generated/ffmpeg.libraries.g.cs)。

## 当前版本适配边界

当前源码直接访问 AutoGen 结构体，原生库需要匹配绑定 ABI。
跨主版本升级需检查结构布局、导出函数与调用约定，不能只替换 DLL 或修改绑定包版本。

`FFmpegAutoGenVersion` 仅集中配置托管依赖版本，不代表所有绑定版本均可直接编译。
切换版本、原生目录或原生构建后应启动新进程；引擎 Shutdown 不卸载进程级原生函数绑定，不能用它热切换 ABI。

不同 ABI 的库不能改名后直接使用。
同一 ABI 主版本下的常规补丁升级通常保持文件名，无需修改源码中的库名。

## 平台与分发

原生库的 LGPL/GPL 与编解码配置由应用分发方选择，
见 [第三方依赖说明](../THIRD-PARTY-NOTICES.txt) 和 [许可证目录](../licenses/)。
