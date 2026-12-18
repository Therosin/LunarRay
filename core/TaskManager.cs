using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using MoonSharp.Interpreter;
using LunarRay.Lua;
using System.Threading;
using System.Threading.Tasks;

using Logger = LunarRay.Logger;

namespace LunarRay.Core;

/// <summary>
/// Lightweight task scheduler with its own timing loop.
/// - setTimeout: one-shot after delay
/// - setInterval: repeats every interval
/// - per-frame tasks: tick every frame with dt
/// Rendering remains on the main thread; use this to schedule game/engine work.
/// </summary>
public static class TaskManager
{
    private static readonly Logger _logger = new("TaskManager");
    private static readonly object _lock = new();
    private static Thread? _thread;
    private static readonly AutoResetEvent _wakeSignal = new(initialState: false);
    private static readonly SemaphoreSlim _backgroundSignal = new(initialCount: 0);
    private static readonly List<Task> _backgroundWorkers = new();
    private static CancellationTokenSource? _cts;
    private static int _running;
    private static int _targetFps = 60;
    private static int _backgroundWorkerCount;
    private static int _nextId = 1;

    private class TimerTask
    {
        public int Id;
        public Action Action = null!;
        public TimeSpan Interval;
        public DateTime NextRun;
        public bool Repeat;
        public bool Cancelled;
    }

    // ---- Lua binding (friendly names) ----
    [LuaBindingGroup("Tasks")]
    [LuaBinding("Tasks.set_timeout", "fn:function;ms:integer", "integer", "set timeout.")]
    [LuaBinding("Tasks.set_interval", "fn:function;ms:integer", "integer", "set interval.")]
    [LuaBinding("Tasks.on_frame", "fn:function", "integer", "on frame.")]
    [LuaBinding("Tasks.cancel", "id:integer", "void", "cancel.")]
    internal static void BindLua(LuaState lua)
    {
        if (lua == null) throw new ArgumentNullException(nameof(lua));
        var lifetime = new LuaTaskLifetime();
        lua.OwnResource(lifetime);

        // Tasks.set_timeout(function, ms) -> id
        lua.RegisterFunction("Tasks.set_timeout", new Func<DynValue, int, int>((fn, ms) =>
        {
            if (fn.Type != DataType.Function) return 0;
            if (ms < 1) ms = 1;
            int id = 0;
            id = SetTimeout(() =>
            {
                var f = fn; // capture
                LuaMainThread.Post(() =>
                {
                    if (lifetime.Take(id))
                    {
                        try { f.Function?.OwnerScript?.Call(f); }
                        catch (Exception ex) { LogSchedulerError("lua-timeout", ex); }
                    }
                });
            }, TimeSpan.FromMilliseconds(ms));
            return lifetime.Add(id);
        }));

        // Tasks.set_interval(function, ms) -> id
        lua.RegisterFunction("Tasks.set_interval", new Func<DynValue, int, int>((fn, ms) =>
        {
            if (fn.Type != DataType.Function) return 0;
            if (ms < 1) ms = 1;
            int id = 0;
            id = SetInterval(() =>
            {
                var f = fn;
                LuaMainThread.Post(() =>
                {
                    if (lifetime.Contains(id))
                    {
                        try { f.Function?.OwnerScript?.Call(f); }
                        catch (Exception ex) { LogSchedulerError("lua-interval", ex); }
                    }
                });
            }, TimeSpan.FromMilliseconds(ms));
            return lifetime.Add(id);
        }));

        // Tasks.on_frame(function(this, dt)) -> id
        lua.RegisterFunction("Tasks.on_frame", new Func<DynValue, int>((fn) =>
        {
            if (fn.Type != DataType.Function) return 0;
            int id = 0;
            id = AddPerFrameTask(dt =>
            {
                var f = fn;
                LuaMainThread.Post(() =>
                {
                    if (lifetime.Contains(id))
                    {
                        try { f.Function?.OwnerScript?.Call(f, DynValue.NewNumber(dt)); }
                        catch (Exception ex) { LogSchedulerError("lua-frame", ex); }
                    }
                });
            });
            return lifetime.Add(id);
        }));

        // Tasks.cancel(id)
        lua.RegisterFunction("Tasks.cancel", new Action<int>(lifetime.CancelOwned));
    }

    private sealed class LuaTaskLifetime : IDisposable
    {
        private readonly HashSet<int> _ids = new();
        public bool IsDisposed { get; private set; }
        public int Add(int id) { _ids.Add(id); return id; }
        public bool Contains(int id) => !IsDisposed && _ids.Contains(id);
        public bool Take(int id) => !IsDisposed && _ids.Remove(id);
        public void CancelOwned(int id) { if (_ids.Remove(id)) Cancel(id); }
        public void Dispose()
        {
            IsDisposed = true;
            foreach (int id in _ids) Cancel(id);
            _ids.Clear();
        }
    }

    private class FrameTask
    {
        public int Id;
        public Action<float> Tick = null!; // dt in seconds
        public bool Cancelled;
    }

    private static readonly List<TimerTask> _timers = new();
    private static readonly List<FrameTask> _frameTasks = new();
    private static readonly ConcurrentQueue<Action> _backgroundWork = new();

    public static bool IsRunning => Volatile.Read(ref _running) != 0;

    /// <summary>Diagnostics: work items queued but not yet started by a worker.</summary>
    public static int PendingBackgroundCount => _backgroundWork.Count;

    /// <summary>Diagnostics: number of background worker threads.</summary>
    public static int BackgroundWorkerCount => _backgroundWorkerCount;

    public static void Start(int targetFps = 60, int backgroundWorkers = 0)
    {
        lock (_lock)
        {
            if (IsRunning) return;
            Interlocked.Exchange(ref _running, 1);
            _targetFps = Math.Clamp(targetFps, 1, 1000);
            _backgroundWorkerCount = backgroundWorkers > 0
                ? backgroundWorkers
                : Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
            _cts = new CancellationTokenSource();
            StartBackgroundWorkers(_cts.Token);
            _thread = new Thread(ThreadLoop) { IsBackground = true, Name = "TaskManager" };
            _thread.Start();
        }
    }

    public static void Stop()
    {
        if (Interlocked.Exchange(ref _running, 0) == 0)
            return;

        _cts?.Cancel();
        _wakeSignal.Set();
        ReleaseBackgroundWorkers();
        _thread?.Join();
        _thread = null;
        if (_backgroundWorkers.Count > 0)
        {
            try { Task.WaitAll(_backgroundWorkers.ToArray(), millisecondsTimeout: 3000); } catch { }
            _backgroundWorkers.Clear();
        }

        _cts?.Dispose();
        _cts = null;
        while (_backgroundSignal.Wait(0)) { }

        lock (_lock)
        {
            _timers.Clear();
            _frameTasks.Clear();
            while (_backgroundWork.TryDequeue(out _)) { }
        }
    }

    public static int SetTimeout(Action action, TimeSpan delay)
        => AddTimer(action, delay, repeat: false);

    public static int SetInterval(Action action, TimeSpan interval)
        => AddTimer(action, interval, repeat: true);

    public static int AddPerFrameTask(Action<float> tick)
    {
        if (tick == null) throw new ArgumentNullException(nameof(tick));
        lock (_lock)
        {
            int id = _nextId++;
            _frameTasks.Add(new FrameTask { Id = id, Tick = tick });
            _wakeSignal.Set();
            return id;
        }
    }

    public static void Cancel(int id)
    {
        lock (_lock)
        {
            foreach (var t in _timers)
                if (t.Id == id) { t.Cancelled = true; break; }
            foreach (var f in _frameTasks)
                if (f.Id == id) { f.Cancelled = true; break; }
        }
        _wakeSignal.Set();
    }

    /// <summary>
    /// Enqueue a background work item to be executed on TaskManager worker threads.
    /// This is intended for deterministic generation/meshing tasks and must not touch GPU resources.
    /// </summary>
    public static void EnqueueBackground(Action work)
    {
        if (work == null) throw new ArgumentNullException(nameof(work));
        _backgroundWork.Enqueue(work);
        _backgroundSignal.Release();
        _wakeSignal.Set();
    }

    private static int AddTimer(Action action, TimeSpan interval, bool repeat)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));
        if (interval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(interval));
        lock (_lock)
        {
            int id = _nextId++;
            _timers.Add(new TimerTask
            {
                Id = id,
                Action = action,
                Interval = interval,
                NextRun = DateTime.UtcNow + interval,
                Repeat = repeat,
            });
            _wakeSignal.Set();
            return id;
        }
    }

    private static void ThreadLoop()
    {
        var sw = new Stopwatch();
        sw.Start();
        double last = sw.Elapsed.TotalSeconds;

        while (IsRunning)
        {
            double now = sw.Elapsed.TotalSeconds;
            float dt = (float)(now - last);
            if (dt < 0) dt = 0;
            last = now;

            List<Action> due = new();
            List<Action<float>> frame = new();

            lock (_lock)
            {
                // collect due timers
                var utc = DateTime.UtcNow;
                for (int i = _timers.Count - 1; i >= 0; i--)
                {
                    var t = _timers[i];
                    if (t.Cancelled) { _timers.RemoveAt(i); continue; }
                    if (utc >= t.NextRun)
                    {
                        due.Add(t.Action);
                        if (t.Repeat)
                        {
                            // reschedule based on interval to avoid drift
                            do { t.NextRun += t.Interval; } while (t.NextRun < utc);
                        }
                        else
                        {
                            _timers.RemoveAt(i);
                        }
                    }
                }

                // collect frame tasks
                for (int i = _frameTasks.Count - 1; i >= 0; i--)
                {
                    var f = _frameTasks[i];
                    if (f.Cancelled) { _frameTasks.RemoveAt(i); continue; }
                    frame.Add(f.Tick);
                }
            }

            // execute outside lock
            foreach (var a in due)
            {
                try { a(); } catch (Exception ex) { LogSchedulerError("timer", ex); }
            }
            foreach (var ft in frame)
            {
                try { ft(dt); } catch (Exception ex) { LogSchedulerError("frame", ex); }
            }

            // sleep to target fps
            int frameMs = (int)Math.Max(1, Math.Round(1000.0 / _targetFps));
            _wakeSignal.WaitOne(frameMs);
        }
    }

    private static void StartBackgroundWorkers(CancellationToken token)
    {
        for (int i = 0; i < _backgroundWorkerCount; i++)
        {
            _backgroundWorkers.Add(Task.Factory.StartNew(
                () => BackgroundWorkerLoop(token),
                token,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default));
        }
    }

    private static void ReleaseBackgroundWorkers()
    {
        int releaseCount = Math.Max(1, _backgroundWorkerCount);
        for (int i = 0; i < releaseCount; i++)
        {
            try { _backgroundSignal.Release(); } catch { break; }
        }
    }

    private static void BackgroundWorkerLoop(CancellationToken token)
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }

        while (!token.IsCancellationRequested)
        {
            try
            {
                _backgroundSignal.Wait(token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (token.IsCancellationRequested)
                break;

            if (!_backgroundWork.TryDequeue(out var work))
                continue;

            try
            {
                work();
            }
            catch (Exception ex)
            {
                LogSchedulerError("background", ex);
            }
        }
    }

    private static void LogSchedulerError(string channel, Exception ex)
    {
        try { Console.Error.WriteLine($"[TaskManager:{channel}] {ex.GetType().Name}: {ex.Message}"); } catch { }
        try { _logger.LogError($"[{channel}] {ex.GetType().Name}: {ex.Message}"); } catch { }
    }
}
