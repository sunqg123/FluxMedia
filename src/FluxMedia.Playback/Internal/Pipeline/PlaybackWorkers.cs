namespace FluxMedia.Playback.Internal;

/// <summary>
/// 阻塞型工作循环各占一个后台线程。仅向已经空闲的线程交接任务，
/// 不让新管线排在尚未退出的解码、设备调用或用户回调之后。
/// </summary>
internal static class PlaybackWorkers
{
    private static readonly Queue<Task> Handoffs = new();
    private static int _idle;
    private static int _generation;

    // 单路最多读包、两轨解码和交付四个线程。只限制闲置资源，不限制播放路数。
    private static readonly int IdleLimit = Environment.ProcessorCount * 4;
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromSeconds(30);

    public static Task Start(Action action)
    {
        // Task 隔离每次执行的上下文、异常及续体，空闲时不保留播放器引用。
        var task = new Task(action, TaskCreationOptions.DenyChildAttach | TaskCreationOptions.RunContinuationsAsynchronously);
        int generation;
        lock (Handoffs)
        {
            if (_idle > Handoffs.Count)
            {
                Handoffs.Enqueue(task);
                Monitor.Pulse(Handoffs);
                return task;
            }
            generation = _generation;
        }

        var thread = new Thread(Run) { IsBackground = true, Name = "FluxMedia playback" };
        if (ExecutionContext.IsFlowSuppressed()) thread.Start((task, generation));
        else
        {
            using (ExecutionContext.SuppressFlow()) thread.Start((task, generation));
        }
        return task;
    }

    private static void Run(object? state)
    {
        var (task, generation) = ((Task, int))state!;
        state = null;
        while (true)
        {
            task.RunSynchronously(TaskScheduler.Default);
            task = null!;
            lock (Handoffs)
            {
                if (generation != _generation || _idle >= IdleLimit) return;
                _idle++;
                try
                {
                    // 每个在途任务已预留一个等待者。超时和关闭都不能遗失已交接的任务。
                    while (Handoffs.Count == 0)
                    {
                        if (generation != _generation || !Monitor.Wait(Handoffs, IdleLifetime) && Handoffs.Count == 0)
                            return;
                    }
                    task = Handoffs.Dequeue();
                }
                finally { _idle--; }
            }
        }
    }

    public static void Clear()
    {
        lock (Handoffs)
        {
            _generation++;
            Monitor.PulseAll(Handoffs);
        }
    }
}
