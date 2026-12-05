using System.Threading;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class LuaMainThreadTests
{
    [TestMethod]
    public void EnsureMainThread_ThrowsOnWorkerThread()
    {
        LuaMainThread.MarkMainThread();
        Exception? captured = null;

        var t = new Thread(() =>
        {
            try
            {
                LuaMainThread.EnsureMainThread();
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });

        t.Start();
        t.Join();

        Assert.IsNotNull(captured);
        Assert.IsInstanceOfType(captured, typeof(InvalidOperationException));
    }

    [TestMethod]
    public void RunQueued_RespectsMaxLimit()
    {
        LuaMainThread.MarkMainThread();
        int count = 0;

        LuaMainThread.Post(() => Interlocked.Increment(ref count));
        LuaMainThread.Post(() => Interlocked.Increment(ref count));
        LuaMainThread.Post(() => Interlocked.Increment(ref count));

        LuaMainThread.RunQueued(max: 2);
        Assert.AreEqual(2, count);

        LuaMainThread.RunQueued();
        Assert.AreEqual(3, count);
    }
}
