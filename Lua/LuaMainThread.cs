using System.Collections.Concurrent;

using Logger = LunarRay.Logger;

namespace LunarRay.Lua;

/// <summary>
/// Central place to mark and use the Lua/main thread. Friendly API:
/// - MarkMainThread(): call once from the thread that should run Lua
/// - IsMainThread: quick check
/// - EnsureMainThread(): throws if not on main
/// - Post(Action): queue work to run on main thread
/// - RunQueued(): drain queued work; call this once per frame on the main thread
/// </summary>
public static class LuaMainThread
{
    private static readonly Logger _logger = new("LuaMainThread");
    private static int _mainId;
    private static readonly ConcurrentQueue<Action> _queue = new();

    public static void MarkMainThread()
        => _mainId = Thread.CurrentThread.ManagedThreadId;

    public static bool IsMainThread
        => Thread.CurrentThread.ManagedThreadId == _mainId;

    public static void EnsureMainThread()
    {
        if (!IsMainThread)
            throw new InvalidOperationException("Lua work must run on the main thread. Use LuaMainThread.Post to marshal.");
    }

    public static void Post(Action work)
    {
        if (work == null) return;
        _queue.Enqueue(work);
    }

    public static void RunQueued(int max = int.MaxValue)
    {
        int n = 0;
        while (n < max && _queue.TryDequeue(out var a))
        {
            try { a(); }
            catch (Exception ex) { try { _logger.LogError($"Queued work failed: {ex.GetType().Name}: {ex.Message}"); } catch { } }
            n++;
        }
    }
}

