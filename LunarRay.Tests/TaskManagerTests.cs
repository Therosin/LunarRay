using System.Diagnostics;
using System.Threading;
using LunarRay.Core;

namespace LunarRay.Tests;

[TestClass]
public sealed class TaskManagerTests
{
    [TestCleanup]
    public void Cleanup()
    {
        TaskManager.Stop();
    }

    [TestMethod]
    public void StartAndStop_AreIdempotent()
    {
        TaskManager.Start(targetFps: 120, backgroundWorkers: 1);
        TaskManager.Start(targetFps: 120, backgroundWorkers: 1);
        Assert.IsTrue(TaskManager.IsRunning);

        TaskManager.Stop();
        TaskManager.Stop();
        Assert.IsFalse(TaskManager.IsRunning);
    }

    [TestMethod]
    public void SetTimeout_ExecutesAction()
    {
        TaskManager.Start(targetFps: 240, backgroundWorkers: 1);
        using var fired = new ManualResetEventSlim(false);

        TaskManager.SetTimeout(() => fired.Set(), TimeSpan.FromMilliseconds(25));

        Assert.IsTrue(fired.Wait(TimeSpan.FromSeconds(2)), "Timeout action did not fire.");
    }

    [TestMethod]
    public void SetInterval_CancelStopsFurtherExecutions()
    {
        TaskManager.Start(targetFps: 240, backgroundWorkers: 1);
        int ticks = 0;
        using var atLeastThree = new ManualResetEventSlim(false);

        int id = TaskManager.SetInterval(() =>
        {
            int current = Interlocked.Increment(ref ticks);
            if (current >= 3)
                atLeastThree.Set();
        }, TimeSpan.FromMilliseconds(20));

        Assert.IsTrue(atLeastThree.Wait(TimeSpan.FromSeconds(2)), "Interval did not fire enough times.");
        TaskManager.Cancel(id);
        int snapshot = Volatile.Read(ref ticks);
        Thread.Sleep(120);
        int after = Volatile.Read(ref ticks);

        Assert.AreEqual(snapshot, after, "Interval continued firing after cancel.");
    }

    [TestMethod]
    public void EnqueueBackground_ExecutesWork()
    {
        TaskManager.Start(targetFps: 120, backgroundWorkers: 1);
        using var fired = new ManualResetEventSlim(false);

        TaskManager.EnqueueBackground(() => fired.Set());

        Assert.IsTrue(fired.Wait(TimeSpan.FromSeconds(2)), "Background work item did not execute.");
    }

    [TestMethod]
    public void Stop_CompletesPromptly()
    {
        TaskManager.Start(targetFps: 60, backgroundWorkers: 1);
        var sw = Stopwatch.StartNew();
        TaskManager.Stop();
        sw.Stop();

        Assert.IsFalse(TaskManager.IsRunning);
        Assert.IsTrue(sw.Elapsed < TimeSpan.FromSeconds(3), $"TaskManager.Stop took too long: {sw.Elapsed}.");
    }
}
