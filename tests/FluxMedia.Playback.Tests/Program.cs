using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using FluxMedia.Core.Models;
using FluxMedia.Playback;
using FluxMedia.Playback.Internal;
using FluxMedia.Playback.Internal.Audio;

// 从仓库根目录运行。固定测试媒体由本地 FFmpeg 生成，无需网络或外部测试数据。
var native = Path.GetFullPath(args.FirstOrDefault() ?? "FFmpeg/win-x64/native");
var ffmpeg = args.Length > 1 ? args[1] : Path.Combine(native, "ffmpeg.exe");
var directory = Directory.CreateTempSubdirectory("FluxMedia-");
var options = new PlaybackOptions { VideoAcceleration = VideoAccelerationMode.Disabled, InitialMuted = true };
var fps100 = Path.Combine(directory.FullName, "100fps.mp4");
var av = Path.Combine(directory.FullName, "audio.mp4");
var vfr = Path.Combine(directory.FullName, "vfr.mp4");

// 租约仍存活时底层内存不可复用，跨引擎代次归还不能重新填满空闲池。
var rented = VideoFramePool.Rent(1920 * 1080 * 4);
var original = rented.Memory;
rented.AddReference();
rented.Release();
Check(VideoFramePool.IdleBytes == 0, "active lease returned prematurely");
rented.Release();
var reused = VideoFramePool.Rent(original.Length);
Check(original.Equals(reused.Memory), "same-size frame should reuse memory");
VideoFramePool.Clear();
reused.Release();
Check(VideoFramePool.IdleBytes == 0, "late release populated new pool");
var buffers = Enumerable.Range(0, 13).Select(_ => VideoFramePool.Rent(1920 * 1080 * 4)).ToArray();
foreach (var buffer in buffers) buffer.Release();
Check(VideoFramePool.IdleBytes is > 0 and <= VideoFramePool.IdleLimit, "idle frame budget");
VideoFramePool.Clear();
Console.WriteLine($"PASS shared BGRA budget, lease lifetime, generation, CPU slots={VideoDecodeBudget.Limit}");

// 交付线程阻塞期间只保留最新一帧。结束应排空该帧，进度不能挤掉它。
using (var entered = new ManualResetEventSlim())
using (var release = new ManualResetEventSlim())
{
    var delivered = new List<long>();
    using var pump = new PlaybackFramePump(new PlaybackVideoFrameHub(), frame =>
    {
        delivered.Add(frame.Sequence);
        if (frame.Sequence != 1) return;
        entered.Set();
        release.Wait();
    }, _ => delivered.Add(-1));
    var work = pump.RunAsync(CancellationToken.None);
    VideoFrame Picture(long n) => new(new VideoFormat(1, 1, 30, PixelFormat.Bgra32),
        new byte[4], TimeSpan.FromMilliseconds(n), n);
    try
    {
        pump.Queue(Picture(1));
        Check(entered.Wait(TimeSpan.FromSeconds(5)), "first delivery");
        pump.Queue(Picture(2));
        pump.Queue(Picture(3));
        pump.NotifyProgress(1);
        pump.Complete();
    }
    finally { release.Set(); }
    await work.WaitAsync(TimeSpan.FromSeconds(5));
    Check(delivered.SequenceEqual(new long[] { 1, 3 }), "latest frame and EOF");
}
using (var cancel = new CancellationTokenSource())
using (var pump = new PlaybackFramePump(new PlaybackVideoFrameHub(), _ => { }, _ => { }))
{
    var work = pump.RunAsync(cancel.Token);
    cancel.Cancel();
    await work.WaitAsync(TimeSpan.FromSeconds(5));
}
var hiddenTimeline = new PlaybackTransport();
var hiddenVersion = hiddenTimeline.Begin(TimeSpan.Zero, true).Version;
Check(hiddenTimeline.UpdateVideo(hiddenVersion, TimeSpan.FromSeconds(2), 2), "hidden position");
Check(!hiddenTimeline.UpdateVideo(hiddenVersion, TimeSpan.Zero, 1), "late visible frame rewound position");
Check(hiddenTimeline.UpdateVideo(hiddenVersion, TimeSpan.FromSeconds(2), 2), "flush deferred picture");
var nextVersion = hiddenTimeline.Begin(TimeSpan.Zero, true).Version;
Check(!hiddenTimeline.UpdateVideo(hiddenVersion, TimeSpan.FromSeconds(3), 3) &&
    hiddenTimeline.UpdateVideo(nextVersion, TimeSpan.Zero, 0), "sequence reset after seek");
Console.WriteLine("PASS backpressure, completion, canceled delivery and hidden frame ordering");

long ticks = 0;
var clock = new PlaybackClock(now: () => ticks);
clock.Start(TimeSpan.FromSeconds(2), 1);
TimeSpan Read() => clock.Position;
Check(Read().TotalSeconds == 2, "clock anchor");
ticks += Stopwatch.Frequency;
clock.SetPaused(true);
ticks += Stopwatch.Frequency * 60;
Check(Read().TotalSeconds == 3, "paused clock");
clock.SetRate(2);
clock.SetPaused(false);
ticks += Stopwatch.Frequency;
clock.SetRate(0.5);
ticks += Stopwatch.Frequency * 2;
Check(Read().TotalSeconds == 6, "rate continuity");
Console.WriteLine("PASS monotonic clock, pause, speed");

var anchor = TimeSpan.FromSeconds(1);
var startup = new PlaybackTransport(() => ticks);
startup.Begin(anchor, false);
startup.VideoReady(startup.Current.Version, anchor, false, 200);
ticks += Stopwatch.Frequency * 10;
startup.Transition(PlaybackState.Playing, false);
ticks += Stopwatch.Frequency * 15 / 100;
Check(startup.Read(out _) == anchor, "paused preview must not consume audio preroll");
startup.AudioReady(startup.Current.Version, TimeSpan.FromMilliseconds(40));
startup.Read(out var lead);
Check(lead.TotalMilliseconds == 40, "device queue remaining");
ticks += Stopwatch.Frequency / 10;
Check(startup.Read(out _).TotalMilliseconds == 1060, "release preroll when PCM ready");
var stalled = new PlaybackTransport(() => ticks);
stalled.Begin(anchor, true);
stalled.VideoReady(stalled.Current.Version, anchor, false, 200);
ticks += Stopwatch.Frequency / 2;
Check(stalled.Read(out _).TotalMilliseconds == 1300, "stalled audio must not block video");
stalled.AudioReady(stalled.Current.Version, TimeSpan.FromMilliseconds(100));
ticks += Stopwatch.Frequency / 10;
Check(stalled.Read(out _).TotalMilliseconds == 1400, "late audio cannot rewind clock");

long offsetTicks = 0;
var offsetSync = new PlaybackTransport(() => offsetTicks);
var first = offsetSync.Begin(TimeSpan.Zero, true);
offsetTicks += Stopwatch.Frequency * 60;
Check(!offsetSync.Current.Started && offsetSync.Read(out _) == TimeSpan.Zero, "wall time cannot force start");
offsetSync.VideoReady(first.Version, TimeSpan.FromMilliseconds(1500), false, 0);
Check(offsetSync.Read(out _) == TimeSpan.Zero, "late video must preserve earlier audio");
offsetTicks += Stopwatch.Frequency / 2;
offsetSync.VideoReady(first.Version, TimeSpan.FromSeconds(7), false, 0);
Check(offsetSync.Read(out _) == TimeSpan.FromMilliseconds(500), "duplicate readiness must not move time");
var second = offsetSync.Begin(anchor, true);
offsetSync.VideoReady(first.Version, TimeSpan.Zero, false, 0);
offsetSync.AudioReady(first.Version, TimeSpan.Zero);
Check(!first.FrameEpoch.IsCurrent && !offsetSync.Current.Started, "retired generation");
offsetSync.InputBlocked(second.Version);
Check(!offsetSync.Current.Started, "backpressure alone must not start the clock");
offsetSync.AudioPending(second.Version, null);
Check(offsetSync.Current.Started && offsetSync.Read(out _) == anchor, "audio-only lead must unblock demux");
var live = offsetSync.Begin(TimeSpan.Zero, true);
offsetSync.InputBlocked(live.Version);
offsetSync.AudioPending(second.Version, anchor);
Check(!offsetSync.Current.Started, "stale audio released live clock");
offsetSync.AudioPending(live.Version, TimeSpan.FromHours(1));
Check(offsetSync.Read(out _) == TimeSpan.FromHours(1), "live origin must use media PTS");
var timeline = new AudioPlaybackTimeline();
timeline.AcceptInput(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(5), false, false);
Check(timeline.TrimLeadingSamples(960, 48000, 1) == 240, "sample accurate seek trim");
timeline.Append(0.995, 1, 0.995);
Check(timeline.HasDiscontinuity(TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(2)), "missing audio gap");
timeline.AcceptInput(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(4), TimeSpan.Zero, true, false);
Check(timeline.NextPosition.TotalSeconds == 3 && timeline.SegmentPending, "retain silent gap");
timeline.Append(1, 1, 1);
timeline.DiscardOutput();
Check(!timeline.HasWritten && timeline.GetPosition(TimeSpan.Zero, out _) == null,
    "expired output retained an audible position");
Check(timeline.NextPosition == TimeSpan.FromSeconds(4) &&
      !timeline.HasDiscontinuity(TimeSpan.FromSeconds(4), TimeSpan.Zero),
    "discarding expired output must preserve decoded time");
timeline.AcceptInput(TimeSpan.FromMilliseconds(3990), TimeSpan.FromSeconds(5), TimeSpan.Zero, true, false);
Check(timeline.TrimLeadingSamples(960, 48000, 1) == 480, "trim overlap");
Console.WriteLine("PASS track offsets, timestamp gaps, overlapping samples, retired timeline");
var pacer = new AudioPacer();
Check(pacer.GetLateSamples(-0.055, 48000, 1024) == 0, "normal jitter must not drop audio");
Check(pacer.GetLateSamples(-0.080, 48000, 4096, prefilling: true) == 3360, "late prefill");
Check(pacer.GetLateSamples(-0.130, 48000, 4096) == 4096, "fully expired PCM");
Check(pacer.GetLateSamples(-0.045, 48000, 4096) is 1679 or 1680, "partial PCM trim");
Check(pacer.GetLateSamples(-0.055, 48000, 1024) == 0, "stop trimming after catch-up");
Console.WriteLine("PASS bounded audio preroll, late audio, partial sample trim");

// 可选的 Windows OpenAL Soft 验证。只为测试进程映射 OpenAL，正式播放器仍选择 WaveOut。
if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("FLUXMEDIA_TEST_OPENAL") is { Length: > 0 } library)
{
    var openAL = NativeLibrary.Load(Path.GetFullPath(library));
    NativeLibrary.SetDllImportResolver(typeof(OpenALPlaybackOutput).Assembly,
        (name, _, _) => name == "libopenal.so.1" ? openAL : IntPtr.Zero);
    await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Task.Run(() =>
    {
        using var output = new OpenALPlaybackOutput(Guid.NewGuid());
        output.Initialize(48000, 2, new AudioBufferPlan(48000, 1024));
        Check(output.IsAvailable && output.UsesLatencyExtension && output.UsesThreadContext,
            output.LastError ?? "missing OpenAL Soft extensions");
        output.SetVolume(0, true);
        var pcm = new byte[4096];
        var maxDelay = TimeSpan.Zero;
        for (var pass = 0; pass < 3; pass++)
        {
            output.Play();
            for (var i = 0; i < 24; i++)
            {
                output.Write(pcm);
                var left = output.GetBufferedDuration(out var latency);
                Check(left >= TimeSpan.Zero && latency >= TimeSpan.Zero, "OpenAL timing");
                if (latency > maxDelay) maxDelay = latency;
                if (i == 10) { output.Pause(); output.Play(); }
            }
            output.Clear();
            Check(output.GetBufferedDuration(out _) == TimeSpan.Zero, "reset OpenAL");
        }
        Console.WriteLine($"PASS OpenAL player={index} max delay={maxDelay.TotalMilliseconds:F2} ms");
    }))).WaitAsync(TimeSpan.FromSeconds(15));
}

FluxEngine.Start(new FluxEngineOptions { FFmpegPath = native, EnableLogging = false });
try
{
    if (Environment.GetEnvironmentVariable("FLUXMEDIA_ENDURANCE") is { Length: > 0 } media)
    {
        await Endurance.RunAsync(Path.GetFullPath(media), options);
        return;
    }

    if (Environment.GetEnvironmentVariable("FLUXMEDIA_STRESS") == "1")
    {
        var longFile = Path.Combine(directory.FullName, "stress.mp4");
        await Generate(longFile, "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=60:duration=67",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=67", "-c:a", "aac", "-g", "60");
        await using var steady = FluxEngine.CreatePlayer();
        await steady.OpenAsync(longFile, options);
        Success(await steady.PlayAsync());
        async Task Scrub(int seed)
        {
            await using var moving = FluxEngine.CreatePlayer();
            await moving.OpenAsync(longFile, options);
            for (var i = 0; i < 60; i++)
            {
                var target = (i * 173 + seed) % 3500;
                Success(await moving.SeekFrameAsync(target).AsTask().WaitAsync(TimeSpan.FromSeconds(8)));
                Check(moving.CurrentFrameIndex == target, "incorrect frame under load");
                if (i % 5 == 0)
                {
                    Success(await moving.ResumeAsync());
                    await Task.Delay(150);
                    Success(await moving.PauseAsync());
                }
                await Task.Delay(50);
            }
            Console.WriteLine($"PASS concurrent seek {seed}, 60 frames");
        }
        var scrubs = Task.WhenAll(Scrub(17), Scrub(257));
        var timer = Stopwatch.StartNew();
        var drift = new List<double>();
        while (timer.Elapsed < TimeSpan.FromSeconds(60))
        {
            await Task.Delay(200);
            Check(steady.State == PlaybackState.Playing, "interrupted long playback");
            var snapshot = steady.GetDiagnosticInfo();
            if (timer.ElapsedMilliseconds > 500 && snapshot?.AudioCurrentTime is { } audio)
            {
                var difference = (audio - (snapshot.VideoCurrentTime ?? throw new Exception("missing video PTS"))).TotalMilliseconds;
                drift.Add(Math.Abs(difference));
                if (Math.Abs(difference) > 70 || timer.Elapsed.TotalSeconds < 3)
                    Console.WriteLine($"T={timer.ElapsedMilliseconds} clock={snapshot.CurrentTime.TotalMilliseconds:F0} V={snapshot.VideoCurrentTime?.TotalMilliseconds:F0} A={audio.TotalMilliseconds:F0} d={difference:F1} VB={snapshot.VideoBufferedDuration} AB={snapshot.Health?.AudioBufferedDuration} driver={snapshot.Health?.AudioDeviceDelay} pool={ThreadPool.ThreadCount} pending={ThreadPool.PendingWorkItemCount}");
            }
        }
        await scrubs;
        Check(drift.Count > 240 && steady.Position.TotalSeconds is > 58 and < 62, "long playback stalled");
        Console.WriteLine($"Long run samples={drift.Count} mean={drift.Average():F1} max={drift.Max():F1} ms");
        Check(drift.Average() < 70 && drift.Max() < 150, "long playback drift");
        await steady.StopAsync();
        return;
    }

    if (OperatingSystem.IsWindows())
    {
        using var output = new NAudioPlaybackOutput(Guid.NewGuid());
        output.Initialize(48000, 2, new AudioBufferPlan(48000, 0));
        if (output.IsAvailable)
        {
            output.SetVolume(0, true);
            output.Play();
            output.Write(new byte[48000 * 4 / 5]);
            Check(output.IsPrimed, "PCM queue ready");
            await Task.Delay(35);
            output.Clear();
            Check(!output.IsPrimed && output.GetBufferedDuration(out var delay) == TimeSpan.Zero
                && delay == TimeSpan.Zero, "old PCM after seek");
            output.Write(new byte[48000 * 4 / 20]);
            Check(!output.IsPrimed, "do not start with partial buffer");
            var drain = Stopwatch.StartNew();
            Check(output.DrainRemaining() > TimeSpan.Zero && output.IsPrimed, "start short tail");
            while (output.DrainRemaining() > TimeSpan.Zero && drain.ElapsedMilliseconds < 1500)
                await Task.Delay(5);
            Check(drain.ElapsedMilliseconds is >= 20 and < 1500, "drain short tail");
            Console.WriteLine($"PASS Windows prefill, reset and short tail ({drain.ElapsedMilliseconds} ms)");
        }
        else Console.WriteLine("SKIP Windows audio device unavailable");
    }

    await Generate(fps100, "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=100:duration=1", "-g", "100", "-sc_threshold", "0");
    await Generate(av, "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=4",
        "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=4", "-c:a", "aac", "-g", "60");
    await Generate(vfr, "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=100:duration=0.2",
        "-vf", "select='eq(mod(n,3),0)+eq(n,1)'", "-fps_mode", "vfr");

    await DeliveryRegression.RunAsync(fps100, av, options);

    // 打开完成后的同步工作不能占住读包线程。
    using (var received = new ManualResetEventSlim())
    await using (var opening = FluxEngine.CreatePlayer())
    {
        opening.VideoFrameReady += (_, _) => received.Set();
        Success(await opening.OpenAndPlayAsync(av, options));
        Check(received.Wait(TimeSpan.FromSeconds(5)), "open continuation blocked demux");
        await opening.StopAsync();
    }
    Console.WriteLine("PASS first frame during synchronous open continuation");

    // 让首个 AAC 包在 1.139 秒左右出现，覆盖 150 ms 写入窗口内及之外的起播间隔。
    var gap = Path.Combine(directory.FullName, "offset.mp4");
    await Generate(gap, "-i", av, "-itsoffset", "1.16", "-i", av, "-map", "0:v:0", "-map", "1:a:0", "-c:a", "copy");
    foreach (var target in new[] { 30, 0, 27 })
    {
        await using var delayed = FluxEngine.CreatePlayer();
        await delayed.OpenAsync(gap, options);
        Success(await delayed.SeekFrameAsync(target));
        await Task.Delay(120);
        Success(await delayed.ResumeAsync());
        await Task.Delay(450 + (30 - target) * 1000 / 30);
        var deviations = new List<double>();
        for (var i = 0; i < 12; ++i)
        {
            await Task.Delay(50);
            if (delayed.GetDiagnosticInfo()?.AudioCurrentTime is { } time)
                deviations.Add(Math.Abs((time - delayed.GetDiagnosticInfo()!.VideoCurrentTime!.Value).TotalMilliseconds));
        }
        if (deviations.Count == 0 && delayed.GetDiagnosticInfo()?.AudioOutputAvailable != true)
        {
            Console.WriteLine("SKIP delayed audio device unavailable");
            break;
        }
        Check(deviations.Count == 12, "missing offset track samples");
        Console.WriteLine($"Delayed audio frame={target} mean={deviations.Average():F1} max={deviations.Max():F1} ms");
        Check(deviations.Average() < 70, "audio started before its PTS");
    }

    // 片头音频超过本地读前上限。普通起播保留片头，拖到无画面区时取第一张可用画面。
    var earlyAudio = Path.Combine(directory.FullName, "early-audio.mkv");
    await Generate(earlyAudio, "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=4",
        "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=10",
        "-vf", "setpts=PTS+6/TB", "-fps_mode", "passthrough", "-c:a", "aac");
    await using (var preview = FluxEngine.CreatePlayer())
    {
        await preview.OpenAsync(earlyAudio, options);
        Success(await preview.SeekAsync(TimeSpan.Zero));
        Check(preview.State == PlaybackState.Paused && preview.Position == TimeSpan.Zero && preview.GetDiagnosticInfo()?.VideoCurrentTime == TimeSpan.FromSeconds(6),
            "zero seek from Ready must find the first picture beyond the audio budget");
        Success(await preview.ResumeAsync());
        await Task.Delay(450);
        Check(preview.Position > TimeSpan.Zero && preview.Position < TimeSpan.FromSeconds(6), "resume from requested time");
        if (preview.GetDiagnosticInfo() is { AudioOutputAvailable: true } sound)
            Check(sound.AudioCurrentTime > TimeSpan.Zero && sound.AudioCurrentTime < TimeSpan.FromSeconds(6), "lost audio intro");
        await preview.StopAsync();
    }
    await using (var intro = FluxEngine.CreatePlayer())
    {
        var progress = new ConcurrentQueue<TimeSpan>();
        intro.PositionChanged += (_, _) => progress.Enqueue(intro.Position);
        var firstPicture = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        intro.VideoFrameReady += (_, e) => firstPicture.TrySetResult(e.Frame.Timestamp);
        await intro.OpenAsync(earlyAudio, options);
        Success(await intro.PlayAsync());
        await Task.Delay(1000);
        var sample = intro.GetDiagnosticInfo();
        if (sample?.AudioOutputAvailable == true)
            Check(sample.AudioCurrentTime > TimeSpan.Zero, "audio queue blocked video input");
        Check(intro.Position > TimeSpan.Zero && progress.Any(p => p > TimeSpan.Zero)
            && sample?.VideoCurrentTime is null, "media time must advance without inventing video PTS");
        Check(!firstPicture.Task.IsCompleted, "early picture during audio intro");
        Check(await firstPicture.Task.WaitAsync(TimeSpan.FromSeconds(8)) == TimeSpan.FromSeconds(6), "lost first video PTS");
        Success(await intro.PauseAsync());
        Success(await intro.SeekAsync(TimeSpan.FromMilliseconds(250)));
        Check(intro.State == PlaybackState.Paused && intro.Position == TimeSpan.FromMilliseconds(250) && intro.GetDiagnosticInfo()?.VideoCurrentTime == TimeSpan.FromSeconds(6), "seek before first keyframe");
        Success(await intro.ResumeAsync());
        await Task.Delay(500);
        Check(intro.Position > TimeSpan.FromMilliseconds(250) && intro.Position < TimeSpan.FromSeconds(6), "resume must preserve audio intro");
        Success(await intro.SeekAsync(TimeSpan.FromMilliseconds(250)));
        Check(intro.State == PlaybackState.Playing && intro.Position >= TimeSpan.FromMilliseconds(250) && intro.Position < TimeSpan.FromSeconds(6), "playing seek before first keyframe");
        await Task.Delay(500);
        if (intro.GetDiagnosticInfo() is { AudioOutputAvailable: true } sound)
            Check(sound.AudioCurrentTime >= TimeSpan.FromMilliseconds(250) && sound.AudioCurrentTime < TimeSpan.FromSeconds(6), "playing seek lost audio intro");
        await intro.StopAsync();
    }
    Console.WriteLine("PASS audio intro, backpressure, seek before first keyframe and resume");

    var tail = Path.Combine(directory.FullName, "tail.mp4");
    await Generate(tail, "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=30:duration=1",
        "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo:d=10", "-c:a", "aac");
    await using (var audioTail = FluxEngine.CreatePlayer())
    {
        await audioTail.OpenAsync(tail, options);
        foreach (var playing in new[] { false, true })
        {
            Success(await audioTail.SeekAsync(TimeSpan.FromSeconds(3)));
            if (!playing)
            {
                Check(audioTail.Position == TimeSpan.FromSeconds(3) && audioTail.GetDiagnosticInfo()?.VideoCurrentTime < TimeSpan.FromSeconds(1),
                    "last picture moved the paused audio clock");
                Success(await audioTail.ResumeAsync());
            }
            await Task.Delay(350);
            if (audioTail.GetDiagnosticInfo() is { AudioOutputAvailable: true } info)
                Check(info.AudioCurrentTime is { } pts && Math.Abs((info.CurrentTime - pts).TotalMilliseconds) < 95,
                    "preview evicted target audio");
        }
    }

    var slowVideo = Path.Combine(directory.FullName, "slow.mp4");
    await Generate(slowVideo, "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=1:duration=3");
    await using (var slow = FluxEngine.CreatePlayer())
    {
        await slow.OpenAsync(slowVideo, options);
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notices = 0;
        slow.PositionChanged += (_, _) => Interlocked.Increment(ref notices);
        slow.StateChanged += (_, state) => { if (state == PlaybackState.Completed) finished.TrySetResult(true); };
        var elapsed = Stopwatch.StartNew();
        Success(await slow.PlayAsync());
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Check(elapsed.Elapsed >= TimeSpan.FromSeconds(3) && notices > 3, "last picture or progress ended early");
    }
    Console.WriteLine("PASS audio tail, low frame rate and video-only progress");

    await using (var seeking = FluxEngine.CreatePlayer())
    {
        await seeking.OpenAsync(fps100, options);
        using var cancel = new CancellationTokenSource();
        var abandoned = seeking.SeekAsync(TimeSpan.FromMilliseconds(500), cancel.Token).AsTask();
        cancel.Cancel();
        try { await abandoned; throw new Exception("expected canceled seek"); }
        catch (OperationCanceledException) { }
        await Task.Delay(380);
        Check(seeking.State == PlaybackState.Ready && seeking.Position == TimeSpan.Zero, "canceled request moved position");

        long id = 0;
        foreach (var n in new[] { 50, 26, 72 })
        {
            Success(await seeking.SeekFrameAsync(n));
            var trace = seeking.GetDiagnosticInfo()!.LastSeek!;
            Check(trace.RequestId > id && !trace.InProgress && trace.StartedAt.HasValue &&
                trace.RequestedPosition == TimeSpan.FromMilliseconds(n * 10) &&
                trace.ActualPosition == seeking.Position, "missing or reused exact seek record");
            id = trace.RequestId;
        }
        var earlier = seeking.SeekAsync(TimeSpan.FromMilliseconds(260)).AsTask();
        using var newest = new CancellationTokenSource();
        var last = seeking.SeekAsync(TimeSpan.FromMilliseconds(720), newest.Token).AsTask();
        newest.Cancel();
        try { await last; throw new Exception("latest drag was not canceled"); }
        catch (OperationCanceledException) { }
        Success(await earlier);
        Check(seeking.Position.TotalMilliseconds == 260, "canceled request replaced a valid queued drag");
        var batch = Enumerable.Range(0, 20).Select(i => seeking.SeekAsync(TimeSpan.FromMilliseconds(i * 10)).AsTask()).ToArray();
        foreach (var ack in await Task.WhenAll(batch)) Success(ack);
        Check(seeking.Position.TotalMilliseconds == 190 && seeking.GetDiagnosticInfo()!.LastSeek!.RequestId > id,
            "last valid drag did not win");
        // 从已进入 Seeking 的回调提交精确定位，不靠延时碰运气。
        Task<PlaybackResult>? exact = null;
        seeking.StateChanged += (_, state) =>
        {
            if (state == PlaybackState.Seeking && exact is null) exact = seeking.SeekFrameAsync(45).AsTask();
        };
        Success(await seeking.SeekAsync(TimeSpan.FromMilliseconds(730)));
        Success(await exact!.WaitAsync(TimeSpan.FromSeconds(8)));
        Check(seeking.CurrentFrameIndex == 45 && seeking.State == PlaybackState.Paused, "exact seek lost to active time seek");
        await seeking.StopAsync();
        Check(!seeking.CanSeek && !seeking.CanStepFrames && seeking.Position == TimeSpan.Zero, "stopped capabilities");
        Check(!(await seeking.SeekAsync(TimeSpan.Zero)).IsSuccess && !(await seeking.PauseAsync()).IsSuccess
            && seeking.State == PlaybackState.Stopped, "stopped command mutated state");
        Success(await seeking.PlayAsync());
        await seeking.StopAsync();
    }
    Console.WriteLine("PASS canceled drag, coalescing, persistent seek diagnostics");

    var firstIndex = VideoFrameIndex.Acquire(fps100);
    var secondIndex = VideoFrameIndex.Acquire(fps100);
    Check(ReferenceEquals(firstIndex, secondIndex), "same file must share a scan");
    await Task.WhenAll(firstIndex.EnsureAsync(0, null, default), secondIndex.EnsureAsync(18, null, default));
    Check(firstIndex.Count is >= 19 and < 100 && firstIndex.Find(TimeSpan.FromMilliseconds(990)) == null,
        "first seek scanned the entire file or returned the partial tail");
    await firstIndex.ReleaseAsync();
    await secondIndex.EnsureAsync(null, null, default);
    Check(secondIndex.Complete && secondIndex.Count == 100, "finish partial index");
    await secondIndex.ReleaseAsync();
    var cached = VideoFrameIndex.Acquire(fps100);
    Check(ReferenceEquals(cached, secondIndex), "reuse finished index");
    await cached.ReleaseAsync();
    var modified = Path.Combine(directory.FullName, "modified.mp4");
    File.Copy(fps100, modified);
    var previous = VideoFrameIndex.Acquire(modified);
    await previous.EnsureAsync(null, null, default);
    await previous.ReleaseAsync();
    File.Copy(vfr, modified, true);
    var updated = VideoFrameIndex.Acquire(modified);
    Check(!ReferenceEquals(previous, updated), "stale index after file change");
    await updated.ReleaseAsync();
    Console.WriteLine("PASS incremental index, concurrent readers, reuse, file replacement");

    await using var player = FluxEngine.CreatePlayer();
    var frames = new ConcurrentQueue<TimeSpan>();
    var pictures = new Dictionary<TimeSpan, byte[]>();
    var compare = true;
    var changed = 0;
    player.VideoFrameReady += (_, e) =>
    {
        if (!compare) return;
        var frame = e.Frame;
        if (pictures.TryGetValue(frame.Timestamp, out var pixels))
        {
            if (!frame.Buffer.Span.SequenceEqual(pixels)) Interlocked.Increment(ref changed);
        }
        else pictures[frame.Timestamp] = frame.Buffer.ToArray();
    };
    TaskCompletionSource<bool>? receivedFrames = null;
    int expectedFrames = 0;
    player.VideoFrameReady += (_, e) =>
    {
        frames.Enqueue(e.Frame.Timestamp);
        if (frames.Count == expectedFrames) Volatile.Read(ref receivedFrames)?.TrySetResult(true);
    };
    Task ExpectFrames(int count)
    {
        frames.Clear();
        expectedFrames = count;
        var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref receivedFrames, signal);
        return signal.Task;
    }
    await player.OpenAsync(fps100, options);
    Check(player.TotalFrames == 100 && player.FrameRate == 100, "metadata");
    for (var i = 0; i < 100; i++)
        await Verify(i * 10, () => player.SeekAsync(TimeSpan.FromMilliseconds(i * 10)));
    Console.WriteLine("PASS 100/100 time seeks from Ready, including last frame");
    for (var i = 99; i >= 0; i--)
        await Verify(i * 10, () => player.SeekFrameAsync(i));
    compare = false;
    Check(pictures.Count == 100 && changed == 0, "pixel mismatch between forward and reverse");
    Check(!(await player.PreviousFrameAsync()).IsSuccess && player.CurrentFrameIndex == 0, "before first");
    Check(!(await player.SeekFrameAsync(100)).IsSuccess, "after last");
    var receivedSteps = ExpectFrames(8);
    var steps = Enumerable.Range(0, 8).Select(_ => player.NextFrameAsync().AsTask()).ToArray();
    foreach (var result in await Task.WhenAll(steps)) Success(result);
    await receivedSteps.WaitAsync(TimeSpan.FromSeconds(12));
    Check(frames.Select(t => t.TotalMilliseconds).SequenceEqual(Enumerable.Range(1, 8).Select(i => i * 10d)), "queued steps");
    await Verify(70, () => player.PreviousFrameAsync());
    await Verify(500, () => player.SeekAsync(TimeSpan.FromMilliseconds(505)), 505);
    Console.WriteLine("PASS 100/100 reverse frame seeks, ordered stepping and boundaries");
foreach (var prior in new[] { 17, 58 })
{
    await Verify(prior * 10, () => player.SeekFrameAsync(prior));
    Success(await player.SeekAsync(player.Duration!.Value));
    Check(player.State == PlaybackState.Paused && player.Position == player.Duration, "paused terminal seek");
    frames.Clear();
    Success(await player.ResumeAsync());
    await Task.Delay(180);
    Check(player.State == PlaybackState.Playing && frames.TryPeek(out var pts) && pts == TimeSpan.Zero, "restart at zero after terminal seek");
    Success(await player.PauseAsync());
    await Task.Delay(60);
    var frozen = player.Position;
    await Task.Delay(140);
    Check(player.State == PlaybackState.Paused && player.Position == frozen, "pause after terminal restart");
}
await Verify(990, () => player.SeekExactAsync(TimeSpan.FromSeconds(1)));
Console.WriteLine("PASS paused terminal seek, restart at zero, pause again and exact last frame");
    await player.OpenAsync(vfr, options);
    Check(player.CurrentFrameIndex == null, "old index cleared");
    int[] stamps = [0, 10, 30, 60, 90, 120, 150, 180];
    foreach (var i in new[] { 5, 0, 1, 6, 2, 4, 3, 7 })
        await Verify(stamps[i], () => player.SeekFrameAsync(i));
    await Verify(30, () => player.SeekAsync(TimeSpan.FromMilliseconds(59)), 59);
    await Verify(30, () => player.SeekExactAsync(TimeSpan.FromMilliseconds(59)));
    // B 帧素材的容器时长可能早于最后一帧 PTS，时间查询以显示时间轴为准。
    await Verify(150, () => player.SeekExactAsync(TimeSpan.FromMilliseconds(160)));
    await Verify(180, () => player.SeekExactAsync(TimeSpan.FromMilliseconds(180)));
    await Verify(180, () => player.SeekExactAsync(TimeSpan.FromMilliseconds(200)));
    Check(player.TotalFrames == stamps.Length, "VFR frame count");
    Console.WriteLine("PASS variable frame rate and non-sequential seeks");

    await player.OpenAsync(av, options);
    await Verify(1000, () => player.SeekFrameAsync(30));
    await Task.Delay(120);
    Check(frames.Count == 1 && player.State == PlaybackState.Paused, "paused preview drift");
    Success(await player.ResumeAsync());
    await Task.Delay(450);
    var diagnostic = player.GetDiagnosticInfo();
    Console.WriteLine($"A/V position={player.Position.TotalMilliseconds:F1} audio={diagnostic?.AudioCurrentTime?.TotalMilliseconds:F1} device={diagnostic?.AudioOutputAvailable}");
    Check(player.Position.TotalMilliseconds is > 1100 and < 1850, "resume pacing");
    var offsets = new List<double>();
    for (var n = 0; n < 12; n++)
    {
        await Task.Delay(50);
        var sample = player.GetDiagnosticInfo();
        if (sample?.AudioCurrentTime is { } time)
            offsets.Add((sample.VideoCurrentTime!.Value - time).TotalMilliseconds);
    }
    if (diagnostic?.AudioOutputAvailable == true)
        Check(offsets.Count == 12, "missing A/V timing samples");
    if (offsets.Count > 0)
    {
        Console.WriteLine($"A/V offsets (ms) {string.Join(", ", offsets.Select(x => x.ToString("F0")))}");
        Check(offsets.Average(Math.Abs) < 95, "A/V estimate outside expected range");
    }
    foreach (var target in new[] { 2100, 500, 1200 })
    {
        Success(await player.SeekAsync(TimeSpan.FromMilliseconds(target)));
        await Task.Delay(350);
        if (diagnostic?.AudioOutputAvailable == true)
        {
            var audio = player.GetDiagnosticInfo()?.AudioCurrentTime;
            Check(audio.HasValue && Math.Abs((player.GetDiagnosticInfo()!.VideoCurrentTime!.Value - audio.Value).TotalMilliseconds) < 95,
                $"playing seek {target}ms video={player.Position} audio={audio}");
        }
    }
    Success(await player.PauseAsync());
    await Task.Delay(60);
    var paused = player.Position;
    await Task.Delay(150);
    Check(player.Position == paused, "pause drift");
    Success(await player.ResumeAsync());
    Success(await player.SetSpeedAsync(2));
    Success(await player.SeekAsync(TimeSpan.FromSeconds(2)));
    Check(player.State == PlaybackState.Playing, "playing seek intent");
    var watch = Stopwatch.StartNew();
    while (player.State == PlaybackState.Playing && watch.Elapsed.TotalSeconds < 5) await Task.Delay(20);
    Console.WriteLine($"end={player.State} pos={player.Position} elapsed={watch.ElapsedMilliseconds} speed={player.Speed}");
    Check(player.State == PlaybackState.Completed && player.Position == player.Duration, "end of media");
    Check(watch.ElapsedMilliseconds is > 500 and < 1800, "2x playback");
    await Verify(0, () => player.SeekFrameAsync(0));
    await player.StopAsync();
    Console.WriteLine("PASS audio/video, resume, pause, rate, seek during playback, EOF, stop");

    // 在生成的 Matroska 测试副本中声明未知音频编码，视频和容器保持可读。
    var unsupported = Path.Combine(directory.FullName, "unsupported.mkv");
    await Generate(unsupported, "-i", av, "-c:a", "copy", "-write_crc32", "0");
    var bytes = await File.ReadAllBytesAsync(unsupported);
    var codec = bytes.AsSpan().IndexOf("A_AAC"u8);
    Check(codec > 0, "fixture missing AAC descriptor");
    "A_XXX"u8.CopyTo(bytes.AsSpan(codec));
    await File.WriteAllBytesAsync(unsupported, bytes);
    await player.OpenAsync(unsupported, options);
    Check((await player.GetMediaInfoAsync()).HasAudio, "audio track detected");
    Success(await player.PlayAsync());
    await Task.Delay(750);
    Check(player.State == PlaybackState.Playing && player.Position > TimeSpan.FromMilliseconds(250)
        && player.GetDiagnosticInfo()?.AudioOutputAvailable == false, "audio failure isolation");
    Success(await player.SetSpeedAsync(2));
    await Task.Delay(350);
    Check(player.Position > TimeSpan.FromMilliseconds(900), "speed without audio");
    await player.StopAsync();
    Console.WriteLine("PASS unsupported audio decoder, video continues and speed changes");

    await using var other = FluxEngine.CreatePlayer();
    await player.OpenAsync(fps100, options);
    await other.OpenAsync(av, options);
    Success(await player.SeekFrameAsync(42));
    Success(await other.PlayAsync());
    await Task.Delay(300);
    Check(player.Position.TotalMilliseconds == 420 && other.Position.TotalMilliseconds > 50, "independent clocks");
    await other.StopAsync();
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    try
    {
        await player.NextFrameAsync(canceled.Token);
        throw new InvalidOperationException("expected cancellation");
    }
    catch (OperationCanceledException) { }
    Check(player.CurrentFrameIndex == 42, "canceled step");
    await player.StopAsync();
    Console.WriteLine("PASS separate players and cancellation");

    var fast = Path.Combine(directory.FullName, "1000fps.mp4");
    await Generate(fast, "-f", "lavfi", "-i", "testsrc2=size=128x96:rate=1000:duration=0.1", "-g", "100");
    await player.OpenAsync(fast, options);
    await Verify(0, () => player.SeekFrameAsync(0));
    await Verify(1, () => player.NextFrameAsync());
    await Verify(99, () => player.SeekFrameAsync(99));
    await Verify(98, () => player.PreviousFrameAsync());
    await player.StopAsync();
    Console.WriteLine("PASS sub-second 1000 fps, 1 ms stepping");

    var recording = Path.Combine(directory.FullName, "recording.mp4");
    await player.OpenAsync(av, options);
    Success(await player.StartRecordingAsync(recording));
    Success(await player.PlayAsync());
    await Task.Delay(850);
    Success(await player.StopRecordingAsync());
    await player.StopAsync();
    Check(new FileInfo(recording).Length > 1000, "recording content");
    await player.OpenAsync(recording, options);
    Check((await player.GetMediaInfoAsync()).HasVideo, "recording can reopen");
    Success(await player.SeekFrameAsync(0));
    await player.StopAsync();
    Console.WriteLine("PASS record, finalize, reopen, decode");

    async Task Verify(int ms, Func<ValueTask<PlaybackResult>> operation, int? positionMs = null)
    {
        // Seek 确认和订阅者实际收到画面是两个信号，共用原来的期限。
        var delivered = ExpectFrames(1);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var result = await operation().AsTask().WaitAsync(deadline.Token);
        if (result.IsSuccess) await delivered.WaitAsync(deadline.Token);
        var target = TimeSpan.FromMilliseconds(ms);
        Check(result.IsSuccess && player.State == PlaybackState.Paused && player.Position == TimeSpan.FromMilliseconds(positionMs ?? ms)
            && frames.SequenceEqual([target]),
            $"target={ms} state={player.State} pos={player.Position} frames={string.Join(',', frames)} {result.Message}");
    }
}
finally
{
    await FluxEngine.ShutdownAsync();
    directory.Delete(recursive: true);
}

static void Success(PlaybackResult result) => Check(result.IsSuccess, result.Message ?? result.Error.ToString());
static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

async Task Generate(string output, params string[] parameters)
{
    var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true };
    foreach (var arg in new[] { "-v", "error" }.Concat(parameters).Concat(["-c:v", "libx264", "-threads", "2", output]))
        info.ArgumentList.Add(arg);
    using var process = Process.Start(info)!;
    await process.WaitForExitAsync();
    Check(process.ExitCode == 0, $"generate {output}");
}
