using FluxMedia.Playback;
using System.Windows.Input;

namespace FluxMedia.Avalonia.Sample.ViewModels;

public sealed partial class PlayerItemViewModel
{
    private CancellationTokenSource? _frameOperation;
    private bool _frameMode;
    private bool _frameBusy;
    private long? _pendingFrame;
    private double _frameNumber;
    private bool _refreshingFrame;
    private string _frameLabel = string.Empty;

    public ICommand FrameModeCommand { get; }
    public ICommand ExitFrameModeCommand { get; }
    public ICommand PlayFramesCommand { get; }
    public ICommand CancelFramesCommand { get; }

    public bool FrameMode
    {
        get => _frameMode;
        private set => SetField(ref _frameMode, value);
    }

    public bool FrameOperationActive => _frameOperation is not null;

    public bool FrameBusy
    {
        get => _frameBusy;
        private set => SetField(ref _frameBusy, value);
    }

    public bool ShowIntermediateFrames { get; set; } = true;
    public bool CanAnalyze => Player.CanStepFrames && !FrameBusy;
    public double FrameMaximum => Math.Max(0, (Player.TotalFrames ?? 1) - 1);
    public string FrameLabel
    {
        get => _frameLabel;
        private set => SetField(ref _frameLabel, value);
    }

    public double FrameNumber
    {
        get => _frameNumber;
        set
        {
            if (_refreshingFrame || !FrameMode || FrameBusy || !double.IsFinite(value)) return;
            var target = (long)Math.Round(Math.Clamp(value, 0, FrameMaximum));
            if (!SetField(ref _frameNumber, (double)target)) return;
            _pendingFrame = target;
            if (_frameOperation is null) _ = RunFrameOperationAsync(DragAsync, dragging: true);
        }
    }

    private Task StartFrameModeAsync() => RunFrameOperationAsync(async token =>
    {
        if (Player.IsPlaying && !Accept(await Player.PauseAsync(token))) return;
        // 已知总帧数时只索引当前位置附近。容器缺少帧数时先确定拖动范围。
        if (Player.TotalFrames is > 0)
        {
            var position = Player.State == PlaybackState.Completed ? TimeSpan.Zero : Player.Position;
            FrameMode = Accept(await Player.SeekExactAsync(position, token));
            return;
        }
        if (!Accept(await Player.PrepareFrameIndexAsync(token))) return;
        var start = Player.State == PlaybackState.Completed ? 0 : Player.CurrentFrameIndex ?? 0;
        FrameMode = Accept(await Player.SeekFrameAsync(start, token));
    });

    // 普通拖动直接定位，逐帧拖动可以改变方向，但每次只前进或后退一帧。
    private async Task DragAsync(CancellationToken token)
    {
        while (_pendingFrame is { } target && !token.IsCancellationRequested)
        {
            var current = Player.CurrentFrameIndex ?? target;
            if (target == current)
            {
                _pendingFrame = null;
                break;
            }
            var next = ShowIntermediateFrames ? current + Math.Sign(target - current) : target;
            if (next == target) _pendingFrame = null;
            if (!await DisplayFrameAsync(next, token, ShowIntermediateFrames)) break;
            FrameLabel = FormatFrame(next);
        }
    }

    private Task PlayFramesAsync() => RunFrameOperationAsync(async token =>
    {
        var current = Player.CurrentFrameIndex ?? 0;
        var start = current >= FrameMaximum ? 0 : current + 1;
        for (var index = start; index <= FrameMaximum; index++)
        {
            token.ThrowIfCancellationRequested();
            if (!await DisplayFrameAsync(index, token, waitForView: true)) return;
            RefreshFrames();
            await Task.Delay(80, token);
            if (Player.State != PlaybackState.Paused || Player.CurrentFrameIndex != index) return;
        }
    });

    private async Task<bool> DisplayFrameAsync(long index, CancellationToken token, bool waitForView)
    {
        var view = waitForView ? _findVideoView() : null;
        if (waitForView && view is null) throw new InvalidOperationException("未找到视频显示控件。");
        if (!Accept(await Player.SeekFrameAsync(index, token))) return false;

        if (view is not null)
        {
            if (Player.GetDiagnosticInfo()?.LastSeek is not
                { FirstFrameTimelineId: long timeline, FirstFrameSequence: long sequence, ActualPosition: TimeSpan timestamp }
                || timestamp != Player.Position)
                throw new InvalidOperationException("未收到定位目标帧。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try { await view.WaitForFrameAsync(timeline, sequence, timestamp, timeout.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("显示控件未提交当前帧，逐帧播放已停止。");
            }
        }
        return Player.State == PlaybackState.Paused && Player.CurrentFrameIndex == index;
    }

    private string FormatFrame(long index) => $"帧号 {index} / {FrameMaximum:0}   ·   {Player.Position.TotalMilliseconds:0.###} ms";

    private async Task RunFrameOperationAsync(Func<CancellationToken, Task> operation, bool dragging = false)
    {
        if (_disposed || _frameOperation is not null) return;
        using var source = new CancellationTokenSource();
        _frameOperation = source;
        OnPropertyChanged(nameof(FrameOperationActive));
        FrameBusy = !dragging;
        ErrorText = string.Empty;
        try { await operation(source.Token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!_disposed) ErrorText = ex.Message; }
        finally
        {
            _frameOperation = null;
            OnPropertyChanged(nameof(FrameOperationActive));
            _pendingFrame = null;
            FrameBusy = false;
            if (!_disposed) RefreshFrames();
        }
    }

    private bool Accept(PlaybackResult result)
    {
        if (!result.IsSuccess) ErrorText = result.Message ?? result.Error.ToString();
        return result.IsSuccess;
    }

    private void RefreshFrames()
    {
        OnPropertyChanged(nameof(CanAnalyze));
        if (!FrameMode) return;
        if (Player.CurrentFrameIndex is not { } index || Player.State is PlaybackState.Stopped or PlaybackState.Failed)
        {
            FrameMode = false;
            return;
        }
        if (_pendingFrame.HasValue || (_frameOperation is not null && !FrameBusy)) return;
        _refreshingFrame = true;
        try
        {
            OnPropertyChanged(nameof(FrameMaximum));
            SetField(ref _frameNumber, (double)index, nameof(FrameNumber));
            FrameLabel = FormatFrame(index);
        }
        finally { _refreshingFrame = false; }
    }
}
