namespace LunarRay.Core.Renderer;

/// <summary>
/// Serialises cache-file teardown and re-open per path across every session in the process. A
/// streamer owns one store at a time, but a world can be left and re-entered (or reset) on a new
/// streamer while the previous one is still draining its writer. Chaining the drain work here keeps
/// a new open from racing an old handle and keeps a directory reset from deleting a file that is
/// still being written.
/// </summary>
public sealed class StoreDrainGate
{
    private readonly object _lock = new();
    private Task _pending = Task.CompletedTask;

    /// <summary>Completes when every enqueued drain has finished. Safe to read at any time.</summary>
    public Task Pending
    {
        get { lock (_lock) return _pending; }
    }

    /// <summary>
    /// Queues drain work to run after everything enqueued before it. The returned task completes
    /// when this item finishes; the gate never runs two drains concurrently.
    /// </summary>
    public Task Enqueue(Func<Task> drain)
    {
        ArgumentNullException.ThrowIfNull(drain);
        lock (_lock)
        {
            _pending = RunAfter(_pending, drain);
            return _pending;
        }

        static async Task RunAfter(Task previous, Func<Task> work)
        {
            try { await previous.ConfigureAwait(false); }
            catch { /* a failed predecessor must not strand later drains */ }
            await work().ConfigureAwait(false);
        }
    }
}
