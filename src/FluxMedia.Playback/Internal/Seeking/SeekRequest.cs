namespace FluxMedia.Playback.Internal;

/// <summary>每个调用方独立取消。进入管线提交后只允许媒体生命周期中止操作。</summary>
internal sealed class SeekRequest(TimeSpan target, CancellationToken caller)
{
    private int _claimed;
    public TimeSpan Target => target;
    public TaskCompletionSource<PlaybackResult> Completion { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Cancel()
    {
        if (Interlocked.CompareExchange(ref _claimed, 1, 0) == 0)
            Completion.TrySetCanceled();
    }

    public bool TryCommit()
    {
        if (caller.IsCancellationRequested) Cancel();
        return Interlocked.CompareExchange(ref _claimed, 1, 0) == 0;
    }
}
