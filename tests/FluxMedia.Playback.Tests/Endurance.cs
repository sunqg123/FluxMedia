using System.Diagnostics;
using FluxMedia.Playback;

internal static class Endurance
{
    // 使用超过 30 分钟的本地音视频文件。全程 1 倍速，不循环，不重新打开。
    public static async Task RunAsync(string media, PlaybackOptions options)
    {
        using var process = Process.GetCurrentProcess();
        await using var player = FluxEngine.CreatePlayer();
        var frames = 0L;
        var previous = -1L;
        var backwards = 0;
        var last = Stopwatch.GetTimestamp();
        var longest = 0L;
        player.VideoFrameReady += (_, e) =>
        {
            var stamp = e.Frame.Timestamp.Ticks;
            if (stamp < Interlocked.Exchange(ref previous, stamp)) Interlocked.Increment(ref backwards);
            var now = Stopwatch.GetTimestamp();
            var gap = now - Interlocked.Exchange(ref last, now);
            if (gap > longest) Interlocked.Exchange(ref longest, gap);
            Interlocked.Increment(ref frames);
        };

        await player.OpenAsync(media, options);
        last = Stopwatch.GetTimestamp();
        var timer = Stopwatch.StartNew();
        var result = await player.PlayAsync();
        if (player.State != PlaybackState.Playing) throw new Exception($"Play failed {result}");
        var drift = new List<double>();
        var missing = 0;
        var minute = 1;
        double peak = 0;
        var outside = 0;
        Console.WriteLine($"Start {DateTimeOffset.Now:O} file={media}");
        while (minute <= 30)
        {
            await Task.Delay(200);
            if (player.State != PlaybackState.Playing) throw new Exception($"Stopped at {timer.Elapsed} state={player.State}");
            var info = player.GetDiagnosticInfo();
            if (timer.ElapsedMilliseconds > 500)
            {
                if (info?.AudioCurrentTime is { } audio && info.AudioOutputAvailable == true)
                {
                    var video = info.VideoCurrentTime ?? throw new Exception("missing video PTS");
                    var difference = (audio - video).TotalMilliseconds;
                    var magnitude = Math.Abs(difference);
                    drift.Add(magnitude);
                    if (magnitude >= 70) outside++;
                    if (magnitude > peak && magnitude >= 70)
                        Console.WriteLine($"peak elapsed={timer.Elapsed.TotalSeconds:F2} V={video.TotalSeconds:F3} A={audio.TotalSeconds:F3} offsetMs={difference:F2} clock={info.CurrentTime.TotalSeconds:F3} audioAgeMs={(DateTimeOffset.UtcNow-info.AudioSampledAt)?.TotalMilliseconds:F1} videoBacklog={info.VideoBufferedDuration} pool={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount} gc={GC.CollectionCount(2)} buffered={info.Health?.AudioBufferedDuration} delay={info.Health?.AudioDeviceDelay}");
                    peak = Math.Max(peak, magnitude);
                }
                else missing++;
            }
            if (timer.Elapsed.TotalMinutes < minute) continue;
            process.Refresh();
            Console.WriteLine($"minute={minute++} elapsed={timer.Elapsed.TotalSeconds:F2} pos={player.Position.TotalSeconds:F3} frames={frames} backwards={backwards} gapMaxMs={longest * 1000.0 / Stopwatch.Frequency:F1} samples={drift.Count} missing={missing} meanMs={drift.DefaultIfEmpty().Average():F2} maxMs={peak:F2} above70ms={outside} wsMiB={process.WorkingSet64 / 1048576.0:F1} privateMiB={process.PrivateMemorySize64 / 1048576.0:F1} handles={process.HandleCount} threads={process.Threads.Count} cpuSeconds={process.TotalProcessorTime.TotalSeconds:F2}");
        }
        var position = player.Position;
        var elapsed = timer.Elapsed;
        await player.StopAsync();
        drift.Sort();
        if (drift.Count > 0) Console.WriteLine($"p95={drift[(int)(drift.Count * .95)]:F2} p99={drift[(int)(drift.Count * .99)]:F2}");
        if (backwards != 0 || longest > Stopwatch.Frequency || frames == 0 ||
            Math.Abs((position - elapsed).TotalSeconds) > 2 ||
            drift.Count <= 30 * 240 || missing != 0 || drift.Average() >= 70 || drift.Max() >= 150)
            throw new Exception("Interrupted playback, missing audio or excessive drift");
        Console.WriteLine($"PASS continuous playback {DateTimeOffset.Now:O}");
    }
}
