using LunarRay.Core.Renderer;

namespace LunarRay.Meshing.Tests;

/// <summary>
/// The drain gate serialises cache teardown per path across sessions, so a re-entered world cannot
/// open the same file while the previous session's writer is still closing.
/// </summary>
[TestClass]
public sealed class StoreDrainGateTests
{
    [TestMethod]
    public async Task DrainsRunInOrderAndNeverOverlap()
    {
        var gate = new StoreDrainGate();
        using var firstStarted = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int active = 0;
        int maxActive = 0;
        var order = new List<int>();
        var orderLock = new object();

        var first = gate.Enqueue(async () =>
        {
            Interlocked.Increment(ref active);
            if (active > maxActive) maxActive = active;
            firstStarted.Set();
            await Task.Run(() => release.Wait(TimeSpan.FromSeconds(10)));
            lock (orderLock) order.Add(1);
            Interlocked.Decrement(ref active);
        });

        Assert.IsTrue(firstStarted.Wait(TimeSpan.FromSeconds(5)), "First drain did not start.");
        var second = gate.Enqueue(async () =>
        {
            Interlocked.Increment(ref active);
            if (active > maxActive) maxActive = active;
            lock (orderLock) order.Add(2);
            Interlocked.Decrement(ref active);
            await Task.CompletedTask;
        });

        // The second drain must not start while the first is still running.
        await Task.Delay(50);
        lock (orderLock) Assert.IsFalse(order.Contains(2), "Second drain started before the first finished.");

        release.Set();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        await second.WaitAsync(TimeSpan.FromSeconds(10));
        await gate.Pending.WaitAsync(TimeSpan.FromSeconds(10));

        lock (orderLock) CollectionAssert.AreEqual(new[] { 1, 2 }, order);
        Assert.AreEqual(1, maxActive, "Drains must never run concurrently.");
    }

    [TestMethod]
    public async Task FailedDrainDoesNotStrandLaterWork()
    {
        var gate = new StoreDrainGate();
        bool recoveredRan = false;
        var boom = gate.Enqueue(() => Task.FromException(new InvalidOperationException("boom")));
        var recovered = gate.Enqueue(() => { recoveredRan = true; return Task.CompletedTask; });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => boom.WaitAsync(TimeSpan.FromSeconds(10)));
        await recovered.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsTrue(recoveredRan, "A failed drain must not prevent later drains from running.");
    }
}
