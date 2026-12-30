# FluxMedia.Avalonia

类库面向 `netstandard2.1`，使用 Avalonia 11 的控件 API 构建。仓库中的 Sample 使用 Avalonia 12。

- FluxPlayerView：视频显示。
- FluxPlayerControl：视频显示、基础操作命令、控制栏显隐和内容容器。

控件直接绑定 Player，列表可使用 ObservableCollection<Player>。
播放器由应用创建、打开和释放；控件挂载或卸载不负责停止或释放 Player。

播放中，控件按窗口刷新节奏提交 CPU 位图或 GPU 纹理。只有单个显示控件且没有其他帧消费者时，播放器才会在转换前合并显示需求。暂停定位可直接提交。控件或父级隐藏、窗口最小化时，播放器仍继续解码、输出音频和推进进度。重新显示时恢复当前画面，暂停、定位和片尾保留目标帧。窗口遮挡和滚出视口不触发此优化。

订阅 `VideoFrameReady` 或迭代 `ReadVideoFramesAsync` 期间，控件隐藏和刷新限流不影响这些公开接口的原有交付规则。`ReceivedFrameCount` 统计控件收到的已转换帧，不能用它推算原始解码帧率。

ControlBarTemplate 提供操作区，OverlayContent 提供业务覆盖内容。
ControlBarTemplate 的数据为 FluxMedia.Avalonia.Bindings.PlayerBinding，由控件内部创建，通过 Presentation 属性提供给外部。
属性通知、UI 派发、时间显示和拖动预览由绑定对象处理；播放规则与真实状态继续由核心 Player 管理。
自行 new PlayerBinding(player) 时须在 UI 线程创建，并在页面结束使用时调用 Dispose 解除事件订阅；Dispose 不会释放 Player。
默认界面档位位于 FluxPlayerControl.DefaultSpeeds，核心不提供界面候选列表。
类库不内置按钮文案、语言包、翻译接口或语言资源键，具体内容和语言处理由使用方控制。
未提供控制栏模板时不会生成操作按钮。全屏由宿主响应 FullScreenRequested。

完整示例在 samples/FluxMedia.Avalonia.Sample，包含示例按钮、文件选择、录制和诊断。
接入说明见 [控件文档](https://github.com/sunqg123/FluxMedia/blob/main/docs/avalonia-controls.md)。
应用需随目标平台提供 FFmpeg 原生库。Linux 音频还依赖系统 OpenAL。[FFmpeg 部署说明](https://github.com/sunqg123/FluxMedia/blob/main/docs/ffmpeg-deployment.md)
