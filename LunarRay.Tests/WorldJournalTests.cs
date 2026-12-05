using LunarRay.Core.World.Streaming;

namespace LunarRay.Tests;

[TestClass]
public sealed class WorldJournalTests
{
    [TestMethod]
    public void ReplayDeterministic_AppliesDeltasInSequenceOrder()
    {
        var journal = new InMemoryWorldJournalStub("world");
        journal.AppendDelta(new WorldJournalDelta(20, new OctreeChunkCoord(0, 0, 0), "B", "h2"));
        journal.AppendDelta(new WorldJournalDelta(10, new OctreeChunkCoord(0, 0, 0), "A", "h1"));
        var appliedOrder = new List<int>();

        var report = journal.ReplayDeterministic(
            delta =>
            {
                appliedOrder.Add(delta.SequenceId);
                return true;
            },
            computeFinalHash: () => "final");

        Assert.IsTrue(report.Success, report.FailureReason);
        CollectionAssert.AreEqual(new[] { 10, 20 }, appliedOrder);
        Assert.AreEqual(2, report.AppliedDeltaCount);
        Assert.AreEqual("final", report.FinalHash);
    }

    [TestMethod]
    public void ReplayDeterministic_StopsWhenDeltaRejected()
    {
        var journal = new InMemoryWorldJournalStub("world");
        journal.AppendDelta(new WorldJournalDelta(1, new OctreeChunkCoord(0, 0, 0), "A", "h1"));
        journal.AppendDelta(new WorldJournalDelta(2, new OctreeChunkCoord(0, 0, 0), "B", "h2"));
        int applied = 0;

        var report = journal.ReplayDeterministic(
            delta =>
            {
                applied++;
                return delta.SequenceId != 2;
            },
            computeFinalHash: () => "partial");

        Assert.IsFalse(report.Success);
        Assert.AreEqual(2, applied);
        Assert.AreEqual(1, report.AppliedDeltaCount);
        StringAssert.Contains(report.FailureReason ?? string.Empty, "Delta 2 rejected");
        Assert.AreEqual("partial", report.FinalHash);
    }
}
