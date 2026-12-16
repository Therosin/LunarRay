using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace LunarRay.Core;

/// <summary>
/// Bounded <see cref="TaskScheduler"/> backed by dedicated <see cref="ThreadPriority.BelowNormal"/>
/// worker threads so CPU-bound terrain meshing, foliage, and column-scan jobs cannot starve the
/// main render/simulation thread or flood the shared .NET ThreadPool.
/// </summary>
public sealed class LowPriorityTaskScheduler : TaskScheduler, IDisposable
{
    public static LowPriorityTaskScheduler Shared { get; } = new(
        Math.Clamp(Environment.ProcessorCount - 2, 2, 16),
        "TerrainWorker");

    private readonly BlockingCollection<Task> _queue = new();
    private readonly Thread[] _threads;
    private int _disposed;

    public LowPriorityTaskScheduler(int workerCount, string threadNamePrefix = "LowPrioWorker")
    {
        if (workerCount < 1)
            throw new ArgumentOutOfRangeException(nameof(workerCount), "Worker count must be at least 1.");

        _threads = new Thread[workerCount];
        for (int i = 0; i < workerCount; i++)
        {
            var thread = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = $"{threadNamePrefix}-{i}",
            };
            try { thread.Priority = ThreadPriority.BelowNormal; } catch { }
            _threads[i] = thread;
            thread.Start();
        }
    }

    public override int MaximumConcurrencyLevel => _threads.Length;

    protected override void QueueTask(Task task)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            _queue.Add(task);
        }
        catch (InvalidOperationException)
        {
            // Queue was completed or scheduler was disposed concurrently.
        }
    }

    // Never inline background terrain work onto the calling (e.g. main render) thread.
    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;

    protected override IEnumerable<Task> GetScheduledTasks() => _queue.ToArray();

    private void WorkerLoop()
    {
        try
        {
            foreach (var task in _queue.GetConsumingEnumerable())
            {
                TryExecuteTask(task);
            }
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _queue.CompleteAdding(); } catch { }

        foreach (var thread in _threads)
        {
            try { thread.Join(millisecondsTimeout: 1000); } catch { }
        }

        _queue.Dispose();
    }
}
