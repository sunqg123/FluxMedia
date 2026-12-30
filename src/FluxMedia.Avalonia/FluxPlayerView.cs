using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluxMedia.Core.Models;
using FluxMedia.Playback;
using LogConverge.Sharp;
using System.Diagnostics;
using AvaloniaPixelFormat = Avalonia.Platform.PixelFormat;
using FluxPixelFormat = FluxMedia.Core.Models.PixelFormat;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;

namespace FluxMedia.Avalonia;

/// <summary>
/// 在 Avalonia 控件中显示播放器视频帧。
/// </summary>
public sealed class FluxPlayerView : UserControl
{
    /// <summary>
    /// 播放器属性。
    /// </summary>
    public static readonly StyledProperty<Player?> PlayerProperty = AvaloniaProperty.Register<FluxPlayerView, Player?>(nameof(Player));

    /// <summary>
    /// 缩放属性。
    /// </summary>
    public static readonly StyledProperty<Stretch> StretchProperty = AvaloniaProperty.Register<FluxPlayerView, Stretch>(nameof(Stretch), Stretch.Uniform);

    /// <summary>
    /// 承载 CPU 位图输出的图像控件。
    /// </summary>
    private readonly Image _image;

    /// <summary>
    /// 保护待显示帧和渲染状态的锁。
    /// </summary>
    private readonly object _frameSync = new();

    /// <summary>
    /// CPU 显示路径复用的可写位图。
    /// </summary>
    private WriteableBitmap? _bitmap;

    /// <summary>
    /// 当前已订阅视频帧事件的播放器。
    /// </summary>
    private Player? _attachedPlayer;

    /// <summary>
    /// 等待下一次界面渲染的视频帧租约。
    /// </summary>
    private VideoFrameLease? _latestFrame;

    /// <summary>
    /// 是否已安排一次界面渲染。
    /// </summary>
    private bool _renderQueued;
    private int _pendingGpu;
    private bool _suspended;
    private Visual[] _ancestors = Array.Empty<Visual>();

    /// <summary>
    /// 清空或换播放器后拒绝旧的显示提交。
    /// </summary>
    private long _displayVersion;

    /// <summary>
    /// 区分可视树的每次附着，过滤过期初始化。
    /// </summary>
    private long _attachmentVersion;

    /// <summary>
    /// 控件是否已从可视树移除。
    /// </summary>
    private volatile bool _isDetached = true;

    /// <summary>
    /// 是否已订阅播放器视频帧事件。
    /// </summary>
    private bool _isSubscribed;

    /// <summary>
    /// 承载共享 GPU 图像的合成器可视对象。
    /// </summary>
    private CompositionSurfaceVisual? _gpuVisual;

    /// <summary>
    /// 负责导入和显示共享纹理的呈现器。
    /// </summary>
    private GpuVideoPresenter? _gpuPresenter;

    /// <summary>
    /// 最近一次 GPU 图像导入或显示失败的原因。
    /// </summary>
    private string? _gpuPresentationError;

    /// <summary>
    /// 是否已成功显示 GPU 帧。
    /// </summary>
    private bool _gpuFramePresented;

    /// <summary>
    /// 控件接收到的视频帧总数。
    /// </summary>
    private long _receivedFrameCount;

    /// <summary>
    /// 实际提交显示的视频帧总数。
    /// </summary>
    private long _renderedFrameCount;

    private (long Timeline, long Sequence, TimeSpan Timestamp) _submitted;
    private event Action? FrameSubmitted;

    /// <summary>在 UI 线程等待指定帧完成控件提交。隐藏时不会提交，调用方可取消等待。</summary>
    public async Task WaitForFrameAsync(long timelineId, long sequence, TimeSpan timestamp, CancellationToken cancellationToken)
    {
        Dispatcher.UIThread.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        var expected = (timelineId, sequence, timestamp);
        if (_submitted == expected) return;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void CheckFrame()
        {
            if (_submitted == expected) done.TrySetResult(true);
        }
        FrameSubmitted += CheckFrame;
        try
        {
            using var registration = cancellationToken.Register(() => done.TrySetCanceled(cancellationToken));
            await done.Task;
        }
        finally { FrameSubmitted -= CheckFrame; }
    }

    private void ConfirmSubmission(VideoFrame frame)
    {
        _submitted = (frame.TimelineId, frame.Sequence, frame.Timestamp);
        Interlocked.Increment(ref _renderedFrameCount);
        FrameSubmitted?.Invoke();
    }

    /// <summary>
    /// 渲染前被更新帧替换的帧数。
    /// </summary>
    private long _replacedFrameCount;

    /// <summary>
    /// 最近一次位图复制耗时（时钟刻度）。
    /// </summary>
    private long _lastUploadElapsedTicks;

    /// <summary>
    /// 初始化 Flux 播放器视图所需的状态和资源。
    /// </summary>
    public FluxPlayerView()
    {
        _image = new Image { Stretch = global::Avalonia.Media.Stretch.Uniform };
        Content = _image;
        Background = Brushes.Black;
    }

    /// <summary>
    /// 当前显示的播放器。
    /// </summary>
    public Player? Player
    {
        get => GetValue(PlayerProperty);
        set => SetValue(PlayerProperty, value);
    }

    /// <summary>
    /// 位图显示时的缩放方式。
    /// </summary>
    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    /// <summary>
    /// 获取当前运行状态和诊断信息。
    /// </summary>
    public FluxPlayerViewDiagnosticInfo GetDiagnosticInfo()
    {
        return new FluxPlayerViewDiagnosticInfo
        {
            PresentationPipeline = _gpuFramePresented ? "GPU shared texture -> Avalonia compositor" : "CPU BGRA -> WriteableBitmap -> Avalonia compositor",
            BackendSelection = "Automatic (configured by UsePlatformDetect in the host application)",
            UsesAvaloniaCompositor = true,
            IsZeroCopyGpuPresentation = _gpuFramePresented,
            GpuPresentationError = _gpuPresentationError,
            ReceivedFrameCount = Interlocked.Read(ref _receivedFrameCount),
            RenderedFrameCount = Interlocked.Read(ref _renderedFrameCount),
            ReplacedFrameCount = Interlocked.Read(ref _replacedFrameCount),
            LastBitmapUploadElapsed = TimeSpan.FromTicks(Interlocked.Read(ref _lastUploadElapsedTicks)),
            PixelSize = _bitmap?.PixelSize
        };
    }

    /// <summary>
    /// 清除 CPU、GPU 画面，并作废此前的显示提交。
    /// </summary>
    public void Clear()
    {
        Dispatcher.UIThread.VerifyAccess();
        lock (_frameSync)
        {
            _displayVersion++;
            _submitted = default;
            _latestFrame?.Dispose();
            _latestFrame = null;
            _renderQueued = false;
        }
        if (_gpuVisual is not null)
            _gpuVisual.Surface = null;
        _gpuFramePresented = false;
        _image.Source = null;
        _image.IsVisible = true;
        _bitmap?.Dispose();
        _bitmap = null;
        _image.InvalidateVisual();
    }

    /// <summary>
    /// 附着后重新关联播放器并初始化显示资源。
    /// </summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isDetached = false;
        _ancestors = this.GetVisualAncestors().ToArray();
        foreach (var ancestor in _ancestors)
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
        UpdateVisibility();
        var version = ++_attachmentVersion;
        AttachPlayer(Player);
        SubscribeToPlayer();
        _ = InitializeGpuPresenterAsync(version);
    }

    /// <summary>
    /// 移除时作废旧任务，再解除订阅和释放资源。
    /// </summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isDetached = true;
        foreach (var ancestor in _ancestors)
            ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _ancestors = Array.Empty<Visual>();
        _attachmentVersion++;
        UnsubscribeFromPlayer();
        Clear();
        DisposeGpuPresenter();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// 响应控件属性变更并更新显示配置。
    /// </summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PlayerProperty)
        {
            AttachPlayer(change.GetNewValue<Player?>());
            ConfigurePlayerVideoOutput();
        }
        else if (change.Property == IsVisibleProperty && !_isDetached)
        {
            UpdateVisibility();
        }
        else if (change.Property == StretchProperty)
        {
            _image.Stretch = change.GetNewValue<Stretch>();
        }
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        // Avalonia 11 和 12 的 WindowStateProperty 字段类型不同，按公共属性名识别变更。
        if (change.Property == IsVisibleProperty || (sender is Window && change.Property.Name == nameof(Window.WindowState)))
            UpdateVisibility();
    }

    // 只在 UI 线程读取可见性。隐藏时保留最新租约，以便恢复已暂停的画面和隐藏期间的 Seek。
    private void UpdateVisibility()
    {
        var hidden = !IsVisible || _ancestors.Any(v => !v.IsVisible || v is Window { WindowState: WindowState.Minimized });
        lock (_frameSync)
        {
            if (hidden == _suspended) return;
            _suspended = hidden;
            // 直播在后台仍推进。恢复后等待新帧，不能把隐藏前积压的画面重新提交给 GPU。
            // 暂停和逐帧预览可能只有一张有效画面，必须保留。
            if (!hidden && _latestFrame is { } pending &&
                (!pending.Frame.IsCurrent || _attachedPlayer is { IsLive: true, IsPlaying: true }))
            {
                _latestFrame = null;
                pending.Dispose();
            }
            QueueRenderIfNeeded();
        }
    }

    /// <summary>
    /// 布局控件并同步 GPU 显示区域。
    /// </summary>
    protected override Size ArrangeOverride(Size finalSize)
    {
        var arranged = base.ArrangeOverride(finalSize);
        if (_gpuVisual is not null)
        {
            UpdateGpuVisualLayout(_gpuVisual, arranged);
        }

        return arranged;
    }

    /// <summary>
    /// 切换当前播放器并重新订阅视频帧。
    /// </summary>
    private void AttachPlayer(Player? player)
    {
        if (ReferenceEquals(_attachedPlayer, player))
        {
            SubscribeToPlayer();
            return;
        }

        UnsubscribeFromPlayer();
        _attachedPlayer?.ConfigureVideoOutput(new VideoOutputCapabilities());
        lock (_frameSync)
            _attachedPlayer = player;
        Clear();
        SubscribeToPlayer();
    }

    /// <summary>
    /// 订阅播放器的视频帧通知。
    /// </summary>
    private void SubscribeToPlayer()
    {
        if (_isDetached || _isSubscribed || _attachedPlayer is null)
            return;
        _attachedPlayer.SubscribeDisplay(OnVideoFrameReady, NeedsDisplayFrame);
        _isSubscribed = true;
    }

    /// <summary>
    /// 解除播放器的视频帧订阅。
    /// </summary>
    private void UnsubscribeFromPlayer()
    {
        if (!_isSubscribed || _attachedPlayer is null)
            return;
        _attachedPlayer.UnsubscribeDisplay(OnVideoFrameReady, NeedsDisplayFrame);
        _isSubscribed = false;
    }

    // 解码线程只读本地状态，不访问 Avalonia 属性。公开订阅、首帧和定位由核心优先处理。
    private bool NeedsDisplayFrame()
    {
        lock (_frameSync)
            return !_isDetached && !_suspended && _latestFrame is null && _pendingGpu < GpuVideoPresenter.MaxPending;
    }

    /// <summary>
    /// 只接收当前播放器的帧，并合并界面渲染请求。
    /// </summary>
    private void OnVideoFrameReady(object? sender, PlaybackVideoFrameEventArgs args)
    {
        lock (_frameSync)
        {
            if (_isDetached || !ReferenceEquals(sender, _attachedPlayer) || !args.Frame.IsCurrent)
                return;
            var lease = args.Frame.Retain();
            Interlocked.Increment(ref _receivedFrameCount);
            if (_latestFrame is not null)
            {
                _latestFrame.Dispose();
                Interlocked.Increment(ref _replacedFrameCount);
            }
            _latestFrame = lease;
            QueueRenderIfNeeded();
        }
    }

    // 持有 _frameSync 时调用。同一刷新只提交一帧，不在 UI 线程等待上一批合成完成。
    private void QueueRenderIfNeeded()
    {
        if (_isDetached || _suspended || _renderQueued || _latestFrame is null ||
            _pendingGpu >= GpuVideoPresenter.MaxPending) return;
        _renderQueued = true;
        var version = _displayVersion;
        Dispatcher.UIThread.Post(() => ScheduleRender(version), DispatcherPriority.Render);
    }

    private void ScheduleRender(long version)
    {
        if (_isDetached || version != _displayVersion) return;
        if (Player?.IsPlaying == true && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RequestAnimationFrame(_ => RenderLatestFrame(version));
            return;
        }
        RenderLatestFrame(version);
    }

    /// <summary>
    /// 当前显示代次才可以取帧或启动 GPU 提交。
    /// </summary>
    private void RenderLatestFrame(long version)
    {
        VideoFrameLease? lease;
        lock (_frameSync)
        {
            if (_isDetached || version != _displayVersion)
                return;
            if (_suspended)
            {
                _renderQueued = false;
                return;
            }
            lease = _latestFrame;
            _latestFrame = null;
        }
        if (lease is null)
        {
            CompleteRender(version);
            return;
        }
        var presenter = _gpuPresenter;
        if (lease.Frame.IsCurrent && lease.Frame.GpuSurface is not null && presenter is not null)
        {
            lock (_frameSync) _pendingGpu++;
            _ = PresentGpuFrameAsync(lease, presenter, version);
            CompleteRender(version);
            return;
        }
        try
        {
            RenderFrame(lease.Frame);
        }
        finally
        {
            lease.Dispose();
            CompleteRender(version);
        }
    }

    /// <summary>
    /// 将 BGRA 像素复制到显示位图。
    /// </summary>
    private void RenderFrame(VideoFrame frame)
    {
        if (!frame.IsCurrent || frame.Format.PixelFormat != FluxPixelFormat.Bgra32 || frame.Format.Width <= 0 || frame.Format.Height <= 0 || frame.Buffer.IsEmpty)
            return;
        var startedAt = Stopwatch.GetTimestamp();
        EnsureBitmap(frame.Format.Width, frame.Format.Height);
        if (_bitmap is null)
            return;
        using (var framebuffer = _bitmap.Lock())
        {
            CopyFrame(frame, framebuffer);
        }
        if (!frame.IsCurrent)
            return;
        if (!ReferenceEquals(_image.Source, _bitmap))
        {
            _image.Source = _bitmap;
        }
        Interlocked.Exchange(ref _lastUploadElapsedTicks, ElapsedSince(startedAt).Ticks);
        if (_gpuFramePresented && _gpuVisual is not null)
            _gpuVisual.Surface = null;
        _gpuFramePresented = false;
        if (!_image.IsVisible) _image.IsVisible = true;
        _image.InvalidateVisual();
        ConfirmSubmission(frame);
    }

    /// <summary>
    /// 按视频尺寸创建或复用显示位图。
    /// </summary>
    private void EnsureBitmap(int width, int height)
    {
        var pixelSize = new PixelSize(width, height);
        if (_bitmap is not null && _bitmap.PixelSize == pixelSize)
            return;
        _bitmap?.Dispose();
        _bitmap = new WriteableBitmap(pixelSize, new Vector(96, 96), AvaloniaPixelFormat.Bgra8888, AlphaFormat.Unpremul);
    }

    /// <summary>
    /// 只为当前附着创建显示资源，旧初始化结果直接丢弃。
    /// </summary>
    private async Task InitializeGpuPresenterAsync(long version)
    {
        GpuVideoPresenter? created = null;
        try
        {
            var elementVisual = ElementComposition.GetElementVisual(this);
            if (elementVisual is null)
                return;
            var compositor = elementVisual.Compositor;
            var interop = await compositor.TryGetCompositionGpuInterop();
            if (_isDetached || version != _attachmentVersion || interop is null)
                return;
            created = new GpuVideoPresenter(compositor.CreateDrawingSurface(), interop);
            var visual = compositor.CreateSurfaceVisual();
            UpdateGpuVisualLayout(visual, Bounds.Size);
            _gpuPresenter = created;
            _gpuVisual = visual;
            created = null;
            ElementComposition.SetElementChildVisual(this, visual);
            ConfigurePlayerVideoOutput();
        }
        catch (Exception exception)
        {
            if (!_isDetached && version == _attachmentVersion)
            {
                _gpuPresentationError = exception.Message;
                FluxEngine.Logger.Write(LogLevel.Warning, nameof(FluxPlayerView),
                    $"SessionId={Player?.InstanceId ?? Guid.Empty} Event=GpuPresenterInitFailed", exception);
                DisposeGpuPresenter();
            }
        }
        finally
        {
            if (created is not null)
                await DisposeGpuPresenterAsync(created, _attachedPlayer?.InstanceId ?? Guid.Empty);
        }
    }

    /// <summary>
    /// 提交完成后再次核对代次，旧任务不恢复已清空的画面。
    /// </summary>
    private async Task PresentGpuFrameAsync(VideoFrameLease lease, GpuVideoPresenter presenter, long version)
    {
        try
        {
            var surface = lease.Frame.GpuSurface;
            if (surface is null || !lease.Frame.IsCurrent || !IsCurrentDisplay(version, presenter))
                return;
            if (!_gpuFramePresented)
            {
                FluxEngine.Logger.Info(nameof(FluxPlayerView),
                    $"SessionId={Player?.InstanceId ?? Guid.Empty} Event=GpuFirstFrameSubmitting Surface={surface.Kind} Size={surface.Width}x{surface.Height}");
            }
            await presenter.PresentAsync(surface);
            if (!lease.Frame.IsCurrent || !IsCurrentDisplay(version, presenter))
                return;
            if (_gpuVisual is not null)
                _gpuVisual.Surface = presenter.Surface;
            if (!_gpuFramePresented)
            {
                FluxEngine.Logger.Info(nameof(FluxPlayerView),
                    $"SessionId={Player?.InstanceId ?? Guid.Empty} Event=GpuFirstFramePresented");
            }
            _gpuFramePresented = true;
            _gpuPresentationError = null;
            if (_image.IsVisible) _image.IsVisible = false;
            ConfirmSubmission(lease.Frame);
        }
        catch (Exception exception)
        {
            if (IsCurrentDisplay(version, presenter))
            {
                _gpuFramePresented = false;
                _gpuPresentationError = exception.Message;
                _image.IsVisible = true;
                FluxEngine.Logger.Write(LogLevel.Warning, nameof(FluxPlayerView),
                    $"SessionId={Player?.InstanceId ?? Guid.Empty} Event=GpuPresentationDisabled", exception);
                DisposeGpuPresenter();
            }
        }
        finally
        {
            lease.Dispose();
            lock (_frameSync)
            {
                _pendingGpu--;
                QueueRenderIfNeeded();
            }
        }
    }

    /// <summary>
    /// 判断提交是否仍属于当前画面和呈现器。
    /// </summary>
    private bool IsCurrentDisplay(long version, GpuVideoPresenter presenter) => !_isDetached && version == _displayVersion && ReferenceEquals(presenter, _gpuPresenter);

    /// <summary>
    /// 仅结束本代调度，不能清掉新画面的排队标记。
    /// </summary>
    private void CompleteRender(long version)
    {
        lock (_frameSync)
        {
            if (_isDetached || version != _displayVersion)
                return;
            _renderQueued = false;
            QueueRenderIfNeeded();
        }
    }

    /// <summary>
    /// 将显示端支持的 GPU 能力传给播放器。
    /// </summary>
    private void ConfigurePlayerVideoOutput(bool disableGpu = false)
    {
        var player = Player;
        if (player is null)
            return;
        var presenter = disableGpu ? null : _gpuPresenter;
        player.ConfigureVideoOutput(new VideoOutputCapabilities
        {
            SupportsD3D11SharedTexture = presenter?.SupportsD3D11SharedTexture == true,
            SupportsVulkanOpaqueFileDescriptor = presenter?.SupportsVulkanOpaqueFileDescriptor == true,
            AdapterLuid = presenter?.AdapterLuid
        });
    }

    /// <summary>
    /// 断开 GPU 显示并异步释放导入资源。
    /// </summary>
    private void DisposeGpuPresenter()
    {
        ConfigurePlayerVideoOutput(disableGpu: true);
        ElementComposition.SetElementChildVisual(this, null);
        _gpuVisual = null;
        var presenter = _gpuPresenter;
        _gpuPresenter = null;
        if (presenter is not null)
            _ = DisposeGpuPresenterAsync(presenter, _attachedPlayer?.InstanceId ?? Guid.Empty);
    }

    /// <summary>
    /// 异步释放错误必须被观察，且不影响其它显示资源清理。
    /// </summary>
    private static async Task DisposeGpuPresenterAsync(GpuVideoPresenter presenter, Guid instanceId)
    {
        try
        {
            await presenter.DisposeAsync();
        }
        catch (Exception exception)
        {
            FluxEngine.Logger.Error(nameof(FluxPlayerView),
                $"SessionId={instanceId} Event=GpuPresenterCleanupFailed", exception);
        }
    }

    /// <summary>
    /// 更新 GPU 显示区域的尺寸和方向。
    /// </summary>
    private static void UpdateGpuVisualLayout(CompositionSurfaceVisual visual, Size size)
    {
        var width = (float)Math.Max(0, size.Width);
        var height = (float)Math.Max(0, size.Height);
        visual.Size = new NumericsVector2(width, height);
        visual.CenterPoint = new NumericsVector3(width / 2, height / 2, 0);
        visual.Scale = new NumericsVector3(1, -1, 1);
    }

    /// <summary>
    /// 计算从指定计时点开始经过的时长。
    /// </summary>
    private static TimeSpan ElapsedSince(long startedAt)
    {
        var elapsedTimestamp = Stopwatch.GetTimestamp() - startedAt;
        return TimeSpan.FromSeconds((double)elapsedTimestamp / Stopwatch.Frequency);
    }

    /// <summary>
    /// 按源和目标行跨度复制像素。
    /// </summary>
    private static unsafe void CopyFrame(VideoFrame frame, ILockedFramebuffer framebuffer)
    {
        var widthBytes = checked(frame.Format.Width * 4);
        var sourceStride = frame.Stride > 0 ? frame.Stride : widthBytes;
        var source = frame.Buffer.Span;
        var rows = Math.Min(frame.Format.Height, framebuffer.Size.Height);
        var copyBytesPerRow = Math.Min(widthBytes, framebuffer.RowBytes);

        fixed (byte* sourcePointer = source)
        {
            var destinationPointer = (byte*)framebuffer.Address;
            var contiguousLength = checked(rows * widthBytes);
            if (sourceStride == widthBytes && framebuffer.RowBytes == widthBytes && contiguousLength <= source.Length)
            {
                Buffer.MemoryCopy(sourcePointer, destinationPointer, contiguousLength, contiguousLength);
                return;
            }

            for (var row = 0; row < rows; row++)
            {
                var sourceOffset = row * sourceStride;
                if (sourceOffset >= source.Length)
                    break;
                var available = Math.Min(copyBytesPerRow, source.Length - sourceOffset);
                if (available <= 0)
                    break;
                var destination = destinationPointer + row * framebuffer.RowBytes;
                Buffer.MemoryCopy(sourcePointer + sourceOffset, destination, available, available);
            }
        }
    }
}
