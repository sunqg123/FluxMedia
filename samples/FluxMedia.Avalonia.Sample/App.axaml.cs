using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FluxMedia.Avalonia.Sample.Views;
using FluxMedia.Playback;
using LogConverge.Sharp;
using System.Runtime.InteropServices;

namespace FluxMedia.Avalonia.Sample;

/// <summary>
/// 配置应用主题并创建主窗口。
/// </summary>
public sealed partial class App : Application
{
    /// <summary>
    /// 加载应用界面和主题资源。
    /// </summary>
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    /// <summary>
    /// 应用框架就绪后创建主窗口。
    /// </summary>
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var ffmpegRoot = ResolveFFmpegRoot();
            // 当前日志包只包含 Windows x64 的原生库。
            var enableLogging = OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
            if (enableLogging)
            {
                Log.Initialize(Path.Combine("Logs", "Sample"), enabled: true);
                Log.Info(nameof(App),
                    $"Event=SampleStarting PlaybackVersion={typeof(Player).Assembly.GetName().Version} Runtime={RuntimeInformation.FrameworkDescription} Architecture={RuntimeInformation.ProcessArchitecture}");
            }
            FluxEngine.Start(new FluxEngineOptions
            {
                FFmpegPath = ffmpegRoot,
                EnableLogging = enableLogging,
                MaxPlaybackRate = 20.0,
            });
            desktop.Exit += (_, _) =>
            {
                try
                {
                    FluxEngine.Shutdown();
                }
                catch (Exception)
                {
                    // 引擎已记录关闭错误，退出流程继续完成。
                }
            };
            desktop.MainWindow = new MainWindow();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// 查找可用的 FFmpeg 原生库目录。
    /// </summary>
    private static string? ResolveFFmpegRoot()
    {
        var environment = Environment.GetEnvironmentVariable("FLUXMEDIA_FFMPEG_ROOT");
        if (FFmpegLibraries.IsAvailable(environment))
        {
            return environment;
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "FFmpeg", RuntimeInformation.RuntimeIdentifier, "native");
            if (FFmpegLibraries.IsAvailable(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
