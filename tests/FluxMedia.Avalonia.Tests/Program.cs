using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using FluxMedia.Avalonia;
using FluxMedia.Playback;
using System.Diagnostics;

internal sealed class ViewTest : Application
{
    private static string[] _args = [];

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length < 1 || !File.Exists(args[0]))
        {
            Console.Error.WriteLine("Usage: <video> [Disabled|Auto|RequireHardware] [FFmpeg directory]");
            return 2;
        }
        _args = args;
        return AppBuilder.Configure<ViewTest>().UsePlatformDetect()
            .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Dispatcher.UIThread.Post(Run);
        base.OnFrameworkInitializationCompleted();
    }

    private async void Run()
    {
        var exit = 1;
        var players = new List<Player>();
        var views = new List<FluxPlayerView>();
        var panel = new WrapPanel();
        var window = new Window
        {
            Width = 820, Height = 500, ShowActivated = false, ShowInTaskbar = false,
            Position = new PixelPoint(-6000, -6000), WindowStartupLocation = WindowStartupLocation.Manual,
            Content = panel
        };
        try
        {
            var mode = Enum.Parse<VideoAccelerationMode>(_args.ElementAtOrDefault(1) ?? "Auto");
            FluxEngine.Start(new FluxEngineOptions
            {
                FFmpegPath = Path.GetFullPath(_args.ElementAtOrDefault(2) ?? "FFmpeg/win-x64/native"),
                EnableLogging = false
            });
            for (var i = 0; i < 4; i++)
            {
                var player = FluxEngine.CreatePlayer();
                players.Add(player);
                var view = new FluxPlayerView { Player = player, Width = 400, Height = 220 };
                views.Add(view);
                panel.Children.Add(view);
            }
            window.Show();
            var options = new PlaybackOptions { InitialMuted = true, VideoAcceleration = mode };
            var opened = await Task.WhenAll(players.Select(p => p.OpenAndPlayAsync(Path.GetFullPath(_args[0]), options).AsTask()));
            foreach (var result in opened)
                if (!result.IsSuccess) throw new Exception(result.Message);

            long[] Counts() => views.Select(v => v.GetDiagnosticInfo().RenderedFrameCount).ToArray();
            async Task CheckSuspended()
            {
                await Task.Delay(200); // 允许已经发出的 GPU 提交完成
                var counts = Counts();
                var received = views.Select(v => v.GetDiagnosticInfo().ReceivedFrameCount).ToArray();
                var start = players.Select(p => p.Position).ToArray();
                await Until(() => players.Select((p, i) => p.Position - start[i] > TimeSpan.FromMilliseconds(250)).All(x => x),
                    "hidden clock stopped");
                if (!received.SequenceEqual(views.Select(v => v.GetDiagnosticInfo().ReceivedFrameCount)))
                    throw new Exception("hidden frames still being converted");
                if (!counts.SequenceEqual(Counts())) throw new Exception("invisible view still rendering");
            }

            await Until(() => Counts().All(n => n >= 5), "initial frames");
            panel.IsVisible = false;
            await CheckSuspended();

            // 公开消费者随时加入或离开，不能受单个隐藏视图的需求影响。
            int events = 0;
            void CountFrame(object? sender, PlaybackVideoFrameEventArgs args) => Interlocked.Increment(ref events);
            players[0].VideoFrameReady += CountFrame;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                int samples = 0;
                await foreach (var frame in players[1].ReadVideoFramesAsync(timeout.Token))
                {
                    if (frame.Buffer.IsEmpty && !frame.IsGpuBacked) throw new Exception("empty frame");
                    if (++samples == 6) break;
                }
                await Until(() => Volatile.Read(ref events) >= 5, "hidden event subscriber");
            }
            finally { players[0].VideoFrameReady -= CountFrame; }
            await CheckSuspended();

            var before = Counts();
            var paused = views.Select(v => v.GetDiagnosticInfo().ReceivedFrameCount).ToArray();
            foreach (var player in players) await player.PauseAsync();
            await Until(() => views.Select((v, i) => v.GetDiagnosticInfo().ReceivedFrameCount > paused[i]).All(x => x),
                "last unconverted frame on pause");
            panel.IsVisible = true;
            await Until(() => Counts().SequenceEqual(before.Select(n => n + 1)), "restore hidden pause");
            panel.IsVisible = false;
            before = Counts();
            foreach (var player in players)
            {
                var seek = await player.SeekFrameAsync(10);
                if (!seek.IsSuccess) throw new Exception(seek.Message);
            }
            if (!Counts().SequenceEqual(before)) throw new Exception("hidden seek submitted frames");
            panel.IsVisible = true;
            await Until(() => Counts().SequenceEqual(before.Select(n => n + 1)), "restore paused frame");
            if (players.Any(p => p.CurrentFrameIndex != 10 || p.State != PlaybackState.Paused))
                throw new Exception("wrong frame after restore");
            foreach (var player in players) await player.ResumeAsync();
            await Until(() => Counts().Zip(before).All(pair => pair.First > pair.Second + 3), "resume");

            window.WindowState = WindowState.Minimized;
            await Until(() => window.WindowState == WindowState.Minimized, "minimize");
            await CheckSuspended();
            before = Counts();
            window.WindowState = WindowState.Normal;
            await Until(() => Counts().Zip(before).All(pair => pair.First > pair.Second + 3), "restore window");
            // 在正常播放仍可能有 GPU 提交在途时定位，然后连续正反向选帧。
            foreach (var target in new[] { 17, 18, 6, 9, 2 })
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await Task.WhenAll(players.Select(async (player, i) =>
                {
                    if (!(await player.SeekFrameAsync(target)).IsSuccess) throw new Exception("seek during presentation");
                    if (player.GetDiagnosticInfo()?.LastSeek is not
                        { FirstFrameTimelineId: long id, FirstFrameSequence: long sequence, ActualPosition: TimeSpan pts }
                        || id == 0 || pts != player.Position) throw new Exception("missing target");
                    await views[i].WaitForFrameAsync(id, sequence, pts, deadline.Token);
                }));
                if (players.Any(p => p.CurrentFrameIndex != target || p.State != PlaybackState.Paused))
                    throw new Exception($"wrong frame after seek to {target}");
            }
            foreach (var player in players) await player.ResumeAsync();
            var resumed = Counts();
            await Until(() => Counts().Zip(resumed).All(pair => pair.First > pair.Second + 4), "final resume");
            if (views.Any(v => v.GetDiagnosticInfo().GpuPresentationError is not null))
                throw new Exception("GPU presentation failure");

            var gpu = views.Count(v => v.GetDiagnosticInfo().IsZeroCopyGpuPresentation);
            Console.WriteLine($"PASS {mode} GPU={gpu}/{views.Count}, hide, public event, async reader, pause, seek, resume, minimize, restore");
            exit = 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
        }
        finally
        {
            window.Close();
            foreach (var player in players) await player.DisposeAsync();
            await FluxEngine.ShutdownAsync();
            ((IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!).Shutdown(exit);
        }
    }

    private static async Task Until(Func<bool> condition, string stage)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(5)) throw new TimeoutException(stage);
            await Task.Delay(20);
        }
    }
}
