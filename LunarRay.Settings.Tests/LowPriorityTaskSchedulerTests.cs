using System.Threading;
using System.Threading.Tasks;
using LunarRay.Core;

namespace LunarRay.Settings.Tests;

[TestClass]
public sealed class LowPriorityTaskSchedulerTests
{
    [TestMethod]
    public async Task QueuedTasksRunBelowNormalAndPreserveSchedulerAcrossAwait()
    {
        using var scheduler = new LowPriorityTaskScheduler(2, "TestLowPrio");

        var (beforeAwaitPriority, afterAwaitPriority, afterAwaitScheduler) = await Task.Factory.StartNew(
            async () =>
            {
                var before = Thread.CurrentThread.Priority;
                await Task.Delay(5);
                var after = Thread.CurrentThread.Priority;
                return (before, after, TaskScheduler.Current);
            },
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            scheduler).Unwrap();

        Assert.AreEqual(ThreadPriority.BelowNormal, beforeAwaitPriority);
        Assert.AreEqual(ThreadPriority.BelowNormal, afterAwaitPriority);
        Assert.AreSame(scheduler, afterAwaitScheduler);
    }

    [TestMethod]
    public async Task DoesNotInlineWorkOntoCallingThread()
    {
        using var scheduler = new LowPriorityTaskScheduler(1, "TestNoInline");
        int callerThreadId = Environment.CurrentManagedThreadId;

        int workerThreadId = await Task.Factory.StartNew(
            () => Environment.CurrentManagedThreadId,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            scheduler);

        Assert.AreNotEqual(callerThreadId, workerThreadId);
    }
}
