# 项目引用示例

Sample 使用 .NET 10 和 Avalonia 12.0.4，通过项目引用演示多路播放、`ObservableCollection<Player>` 和自定义控制栏。

## 多路播放和全屏

每张卡片独立创建播放器。重复打开同一直播地址时，各卡片从服务器当前推送的内容开始，网络缓冲可能不同。全屏只改变卡片容器布局，其他播放器继续运行。示例临时静音其他卡片，退出时只恢复由全屏操作静音的播放器，并恢复滚动位置。按 Esc 退出全屏。该音频策略由示例决定，播放器库不自动静音其他实例。

## 逐帧分析

打开本地视频后点击“逐帧分析”。首次扫描期间可以取消。标准和精简控制栏的播放进度条都会切换为帧号刻度。按住滑块向左拖动退帧，向右拖动进帧，松开后停在选定画面。帧号从 0 开始。
默认勾选“拖动时逐帧显示”，左右拖动都会依次显示经过的帧。取消勾选可快速定位。点击“退出分析”恢复普通时间进度条。
“逐帧播放”会等待显示控件提交画面再前进，到达末帧停止。再次点击可从头开始。使用原播放键恢复正常播放。

## 目录结构

| 目录 | 职责 |
| --- | --- |
| `Models` | `PlayerInput` 保存 Demo 的媒体与录制路径 |
| `Views` | 文件选择、卡片布局、自定义控制栏与宿主全屏 |
| `ViewModels` | 主模型直接拥有 Player 集合，条目模型仅管理 Demo 辅助面板 |
| `Commands` | Demo 的输入、录制等命令 |
| `Infrastructure` | 属性变更通知基类 |

`App` 负责引擎初始化，`MainWindowViewModel.Players` 的类型为 `ObservableCollection<Player>`。
`ItemsControl` 的模板数据就是 Player，`FluxPlayerControl.Player` 直接绑定集合项。
`PlayerItemViewModel` 只服务于文件选择、录制和诊断，不再创建播放器，也不处理基础播放命令。
实际应用只需绑定控件，无须使用这个 Demo 辅助模型。

## 播放界面

Sample 在自己的 StandardControlBar 模板中定义播放按钮、进度和音量等操作，绑定类库命令。
控制栏数据类型为 PlayerBinding，控件内部维护适配器；卡片数据仍为 Player，状态标题通过控件 Presentation 绑定。
操作区浮现在视频底部，鼠标移动、画面点击或触摸可显示；播放中闲置后自动隐藏。
拖动、悬停操作栏、键盘操作、展开菜单或发生错误时保留显示。
键盘空闲后恢复自动隐藏，控制栏中的焦点不会永久阻止隐藏。
进度与倍速沿用核心权限，直播禁止 Seek 和倍速。

勾选“精简控制栏”可在两个示例模板之间切换，录制与诊断区域保持常显。
“自定义倍速档位”演示设置 0.1、0.25、0.6、1、1.3、1.8、2.5、4、8、10、12、16、20、25、30 倍，取消勾选后恢复播放器默认档位。
倍速列表由 Sample 设置到 `FluxPlayerControl.PlaybackSpeeds`，不修改核心默认值；音视频共同响应目标倍速。
核心默认范围为 0.1～10。Sample 在 `App.axaml.cs` 将上限配置为 20，自动推算五级音频滤镜。自定义列表中的 25 和 30 会被核心拒绝，界面回读实际倍速。
倍速选择通过 PlayerBinding 显示核心已应用值，待应用标识显示在控制栏；诊断同时显示目标、实际值、请求编号、状态和错误。
暂停时选择速度属于 Accepted，恢复后才提交；暂停中 Seek 会作废未提交目标并刷新选择器。
按钮文字、布局及错误提示均由 Sample 定义；两个类库没有多语言处理或语言资源键。
全屏按钮通知 MainWindow，宿主将同一个播放器控件铺满窗口；再次点击或按 Escape 恢复列表。
不会为全屏另建第二个绑定同一 Player 的显示控件。

集合所有者负责移除和释放 Player。卡片卸载只停止自己的诊断计时器，不停止播放器。
详细用法见 [Avalonia 控件](../../docs/avalonia-controls.md)。

## 从源码运行

从仓库根目录运行。Windows x64 先执行 `git lfs pull` 获取原生 DLL 和 `Sample.mp4`：

```powershell
dotnet run --project samples/FluxMedia.Avalonia.Sample
```

Linux x64 通过环境变量指定仓库里的 FFmpeg 目录。运行前确认系统已安装 OpenAL（`libopenal.so.1`）：

```bash
FLUXMEDIA_FFMPEG_ROOT="$PWD/FFmpeg/linux-x64" dotnet run --project samples/FluxMedia.Avalonia.Sample
```

Sample 先使用环境变量指定的有效目录，再尝试查找 `FFmpeg/<RID>/native`。业务项目如何共用初始化代码见 [FFmpeg 部署说明](../../docs/ffmpeg-deployment.md)。

应用先调用 `FluxEngine.Start`，成功后创建播放器，退出时释放播放器并关闭引擎。直播可在暂停预览时继续录制，恢复时从下一个视频关键帧开始显示。
