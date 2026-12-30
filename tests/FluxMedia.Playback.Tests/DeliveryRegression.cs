using FluxMedia.Core.Models;
using FluxMedia.Playback;
using FluxMedia.Playback.Internal;
using FluxMedia.Playback.Internal.Audio;

internal static class DeliveryRegression
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync(string video, string av, PlaybackOptions options)
    {
        await CallbacksAsync(video, options);
        await ReadersAsync(video, options);
        foreach (var close in new[] { false, true }) await DeviceAsync(av, options, close);
    }

    private static async Task CallbacksAsync(string video, PlaybackOptions options)
    {
        await using var player = FluxEngine.CreatePlayer(options);
        await player.OpenAsync(video, options);
        void Sink(object? sender, PlaybackVideoFrameEventArgs e) { }
        bool Hidden() => false;
        bool Visible() => true;
        Require(!player.NeedsVideoFrame(), "unattached conversion");
        player.SubscribeDisplay(Sink, Hidden);
        player.SubscribeDisplay(Sink, Hidden);
        Require(!player.NeedsVideoFrame(), "two hidden views");
        player.SubscribeDisplay(Sink, Visible);
        Require(player.NeedsVideoFrame(), "one visible view");
        player.UnsubscribeDisplay(Sink, Visible);
        player.UnsubscribeDisplay(Sink, Hidden);
        player.UnsubscribeDisplay(Sink, Hidden);
        Require(!player.NeedsVideoFrame(), "detached conversion");

        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var latest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejected = 0;
        player.VideoFrameReady += (_, e) =>
        {
            if (e.Frame.Timestamp == TimeSpan.FromMilliseconds(450)) latest.TrySetResult(true);
            if (e.Frame.Timestamp != TimeSpan.FromMilliseconds(120)) return;
            try { FluxEngine.Stop(); } catch (InvalidOperationException) { rejected++; }
            try { FluxEngine.Shutdown(); } catch (InvalidOperationException) { rejected++; }
            entered.TrySetResult(true);
            release.Wait();
        };
        Require(player.NeedsVideoFrame(), "public demand");
        try
        {
            var first = player.SeekFrameAsync(12).AsTask();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Require(rejected == 2 && (await first.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess, "sync stop guard");
            Require((await player.SeekFrameAsync(45).AsTask().WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess &&
                player.CurrentFrameIndex == 45 && player.GetDiagnosticInfo()?.LastSeek?.FirstUiRecoveryAttempted == false,
                "previous subscriber stalled seek");
        }
        finally { release.Set(); }
        await latest.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await player.StopAsync();
        Console.WriteLine("PASS display demand, callback reentry and seek under blocked subscriber");
    }

    private static async Task ReadersAsync(string file, PlaybackOptions options)
    {
        await using var player = FluxEngine.CreatePlayer(options);
        await player.OpenAsync(file, options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var firstToken = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        await using var a = player.ReadVideoFramesAsync(firstToken.Token).GetAsyncEnumerator();
        await using var b = player.ReadVideoFramesAsync(timeout.Token).GetAsyncEnumerator();
        var a1 = a.MoveNextAsync().AsTask();
        var b1 = b.MoveNextAsync().AsTask();
        Require((await player.SeekFrameAsync(25)).IsSuccess && await a1 && await b1 &&
            a.Current.Timestamp == TimeSpan.FromMilliseconds(250) && a.Current.Timestamp == b.Current.Timestamp, "broadcast");
        firstToken.Cancel();
        try { await a.MoveNextAsync(); throw new InvalidOperationException("reader cancellation ignored"); }
        catch (OperationCanceledException) { }
        Require((await player.ResumeAsync()).IsSuccess, "resume readers");
        var end = b.Current.Timestamp;
        while (await b.MoveNextAsync()) end = b.Current.Timestamp;
        Require(end == TimeSpan.FromMilliseconds(990), "missing EOF frame");
        await using var late = player.ReadVideoFramesAsync(timeout.Token).GetAsyncEnumerator();
        Require(!await late.MoveNextAsync(), "reader after EOF");
        Require((await player.SeekFrameAsync(5)).IsSuccess, "reopen after EOF");
        await using var next = player.ReadVideoFramesAsync(timeout.Token).GetAsyncEnumerator();
        var nextFrame = next.MoveNextAsync().AsTask();
        Require((await player.SeekFrameAsync(7)).IsSuccess && await nextFrame &&
            next.Current.Timestamp == TimeSpan.FromMilliseconds(70), "new reader after restart");
        var stopped = next.MoveNextAsync().AsTask();
        await player.StopAsync();
        Require(!await stopped, "reader on stop");
        Console.WriteLine("PASS async broadcast, independent cancellation, EOF, replay and stop");
    }

    private static async Task DeviceAsync(string file, PlaybackOptions options, bool blockClose)
    {
        using var release = new ManualResetEventSlim();
        var device = new StalledDevice(blockClose, release);
        var created = 0;
        var session = new PlaybackSession(new FluxEngineOptions(), options, _ =>
        {
            Interlocked.Increment(ref created);
            return device;
        });
        await using var player = new Player(session);
        var initial = FluxEngine.PendingAudioRetirements;
        var seen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        player.VideoFrameReady += (_, _) => seen.TrySetResult(true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try
        {
            Require((await player.OpenAndPlayAsync(file, options)).IsSuccess, "start blocked device");
            await seen.Task.WaitAsync(timeout.Token);
            if (blockClose) await player.StopAsync().AsTask().WaitAsync(timeout.Token);
            while (FluxEngine.PendingAudioRetirements == initial) await Task.Delay(10, timeout.Token);
            Require(!device.Closed, "premature driver disposal");
            if (!blockClose)
            {
                Require(player.GetDiagnosticInfo()?.AudioRetiredFor != null && player.Position > TimeSpan.Zero, "no isolation");
                await player.StopAsync().AsTask().WaitAsync(timeout.Token);
            }
            Require((await player.OpenAndPlayAsync(file, options)).IsSuccess && created == 1, "repeated blocked device");
            await player.StopAsync().AsTask().WaitAsync(timeout.Token);
        }
        finally { release.Set(); }
        while (FluxEngine.PendingAudioRetirements != initial) await Task.Delay(10, timeout.Token);
        Require(device.Closed && device.CloseCount == 1, "deferred cleanup");
        Console.WriteLine($"PASS isolated stalled {(blockClose ? "Dispose" : "Initialize")}, video restart and single release");
    }

    private sealed class StalledDevice(bool blockClose, ManualResetEventSlim release) : IAudioOutputDevice
    {
        public volatile bool Closed;
        public int CloseCount;
        public bool IsAvailable => false;
        public bool IsPrimed => false;
        public string BackendName => "Test";
        public string? LastError => null;
        public AudioOutputState State => AudioOutputState.Unavailable;
        public void Initialize(int rate, int channels, AudioBufferPlan plan) { if (!blockClose) release.Wait(); }
        public void Play() { }
        public void Pause() { }
        public void Stop() { }
        public void Clear() { }
        public void SetVolume(double volume, bool muted) { }
        public TimeSpan GetBufferedDuration(out TimeSpan delay) => delay = TimeSpan.Zero;
        public TimeSpan DrainRemaining() => TimeSpan.Zero;
        public void Write(ReadOnlySpan<byte> pcm) { }
        public void Dispose()
        {
            if (blockClose) release.Wait();
            Interlocked.Increment(ref CloseCount);
            Closed = true;
        }
    }
}
