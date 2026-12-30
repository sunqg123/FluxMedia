using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using FluxMedia.Avalonia.Sample.ViewModels;
using FluxMedia.Playback;
using LogConverge.Sharp;

namespace FluxMedia.Avalonia.Sample.Views;

/// <summary>
/// 承载播放器列表并处理全屏布局。
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>
    /// 管理播放器集合的主视图模型。
    /// </summary>
    private readonly MainWindowViewModel _viewModel;

    /// <summary>
    /// 当前全屏卡片。
    /// </summary>
    private PlayerItemView? _fullScreenItem;

    /// <summary>
    /// 进入全屏前的窗口状态。
    /// </summary>
    private WindowState _previousWindowState;
    private Vector _previousOffset;
    private Thickness _previousMargin;
    private ScrollBarVisibility _previousScrollBar;
    private readonly HashSet<Player> _mutedByFocus = new();
    private Task _audioFocus = Task.CompletedTask;

    /// <summary>
    /// 加载窗口并绑定播放器集合。
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
        _viewModel = new MainWindowViewModel();
        DataContext = _viewModel;
        PlayerList.ContainerPrepared += (_, e) =>
            e.Container.IsVisible = _fullScreenItem is null || ReferenceEquals(PlayerList.ItemFromContainer(e.Container), _fullScreenItem.DataContext);
        _viewModel.Players.CollectionChanged += (_, _) =>
        {
            Dispatcher.UIThread.Post(UpdatePlayerLayout, DispatcherPriority.Loaded);
            if (_fullScreenItem is not null) UpdateAudioFocus();
        };
        PlayerScroll.SizeChanged += (_, _) => UpdatePlayerLayout();
        Opened += (_, _) => UpdatePlayerLayout();
    }

    /// <summary>
    /// 移除指定播放器并处理释放异常。
    /// </summary>
    private async void OnRemoveRequested(object? sender, EventArgs e)
    {
        if (sender is not PlayerItemView { DataContext: Player player } item)
        {
            return;
        }
        if (ReferenceEquals(item, _fullScreenItem))
        {
            ExitFullScreen();
        }
        try
        {
            await _viewModel.RemovePlayerAsync(player);
        }
        catch (Exception exception)
        {
            Log.Error(nameof(MainWindow),
                $"SessionId={player.InstanceId} Event=PlayerRemovalFailed", exception);
        }
    }

    /// <summary>
    /// 切换当前播放器卡片的全屏布局。
    /// </summary>
    private void OnFullScreenRequested(object? sender, EventArgs e)
    {
        if (_fullScreenItem is not null)
        {
            ExitFullScreen();
            return;
        }
        if (sender is not PlayerItemView item)
        {
            return;
        }
        _fullScreenItem = item;
        _previousWindowState = WindowState;
        _previousOffset = PlayerScroll.Offset;
        _previousMargin = PlayerList.Margin;
        _previousScrollBar = PlayerScroll.VerticalScrollBarVisibility;
        PlayerScroll.Offset = default;
        Header.IsVisible = false;
        PlayerList.Margin = new Thickness(0);
        PlayerScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        UpdateContainers();
        UpdateAudioFocus();
        item.SetFullScreen(true);
        WindowState = WindowState.FullScreen;
        Dispatcher.UIThread.Post(UpdatePlayerLayout, DispatcherPriority.Loaded);
    }

    private void UpdateContainers()
    {
        foreach (var player in _viewModel.Players)
        {
            // UniformGrid 排列的是 ItemsControl 生成的容器，隐藏模板内的卡片仍会占一格。
            if (PlayerList.ContainerFromItem(player) is { } container)
                container.IsVisible = _fullScreenItem is null || ReferenceEquals(player, _fullScreenItem.DataContext);
        }
        UpdatePlayerLayout();
    }

    // 用户原本静音的卡片不进入恢复集合。串行处理快速进出全屏，避免异步静音覆盖退出操作。
    private void UpdateAudioFocus() => _audioFocus = ApplyAudioFocusAsync(_audioFocus);

    private async Task ApplyAudioFocusAsync(Task previous)
    {
        await previous;
        var focused = _fullScreenItem?.DataContext as Player;
        _mutedByFocus.RemoveWhere(p => p.IsDisposed || !_viewModel.Players.Contains(p));
        foreach (var player in _viewModel.Players.ToArray())
        {
            var suppress = focused is not null && !ReferenceEquals(player, focused);
            if (player.IsDisposed || (suppress ? player.IsMuted : !_mutedByFocus.Contains(player))) continue;
            try
            {
                var result = await player.SetMutedAsync(suppress);
                if (!result.IsSuccess) continue;
                if (suppress) _mutedByFocus.Add(player);
                else _mutedByFocus.Remove(player);
            }
            catch (ObjectDisposedException) { _mutedByFocus.Remove(player); }
            catch (Exception error)
            {
                Log.Error(nameof(MainWindow), $"SessionId={player.InstanceId} Event=AudioFocusFailed", error);
            }
        }
    }

    /// <summary>
    /// 按窗口宽度切换单双列，全屏只保留一列。
    /// </summary>
    private void UpdatePlayerLayout()
    {
        if (PlayerList.ItemsPanelRoot is UniformGrid panel)
        {
            panel.Columns = _fullScreenItem is not null
                || _viewModel.Players.Count <= 1
                || PlayerScroll.Bounds.Width < 1200 ? 1 : 2;
        }

        UpdateFullScreenSize();
    }

    /// <summary>
    /// 调整全屏卡片尺寸以填满播放区域。
    /// </summary>
    private void UpdateFullScreenSize()
    {
        if (_fullScreenItem is null)
        {
            return;
        }
        _fullScreenItem.Width = Math.Max(1, PlayerScroll.Bounds.Width);
        _fullScreenItem.Height = Math.Max(1, PlayerScroll.Bounds.Height);
    }

    /// <summary>
    /// 退出全屏并恢复播放器列表。
    /// </summary>
    private void ExitFullScreen()
    {
        var item = _fullScreenItem;
        if (item is null)
        {
            return;
        }
        _fullScreenItem = null;
        item.SetFullScreen(false);
        UpdateContainers();
        UpdateAudioFocus();
        Header.IsVisible = true;
        PlayerList.Margin = _previousMargin;
        PlayerScroll.VerticalScrollBarVisibility = _previousScrollBar;
        WindowState = _previousWindowState;
        UpdatePlayerLayout();
        // 全屏期间滚动范围为零，待列表重新测量后再恢复。
        Dispatcher.UIThread.Post(() =>
        {
            if (_fullScreenItem is null) PlayerScroll.Offset = _previousOffset;
        }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 响应未被子控件处理的 Escape 退出全屏。
    /// </summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Key != Key.Escape || _fullScreenItem is null)
        {
            return;
        }
        ExitFullScreen();
        e.Handled = true;
    }

    /// <summary>
    /// 关闭窗口时释放全部播放器。
    /// </summary>
    protected override async void OnClosed(EventArgs e)
    {
        try
        {
            await _viewModel.DisposeAsync();
        }
        catch (Exception exception)
        {
            Log.Error(nameof(MainWindow),
                "Event=WindowCleanupFailed", exception);
        }
        finally
        {
            base.OnClosed(e);
        }
    }
}
