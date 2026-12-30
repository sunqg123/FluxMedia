# Avalonia 多路显示回归

在 Windows 桌面会话中，从仓库根目录运行以下命令。使用至少 10 秒、25 fps 以上的本地 H.264 视频，替换示例路径。

```powershell
dotnet run -c Release --project tests/FluxMedia.Avalonia.Tests -- video.mp4 Disabled
dotnet run -c Release --project tests/FluxMedia.Avalonia.Tests -- video.mp4 Auto
```

程序在屏幕外打开一个窗口，使用四个播放器。验证只绑定显示控件时隐藏和最小化会停止转换、播放进度继续推进。另测公开帧事件和异步读取加入及退出、隐藏时暂停和定位、恢复显示后补交、播放中定位与连续正反选帧。默认加载仓库的 Windows x64 FFmpeg，也可在模式后传入原生库目录。

输出中的 GPU 数量表示使用共享纹理显示的控件数。Auto 允许回退到 CPU。统计依据为控件提交计数，不测量显示器实际刷新或扬声器延迟。
