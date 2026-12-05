using LunarRay.Core;

namespace LunarRay.Tests;

[TestClass]
public sealed class NodeTests
{
    [TestMethod]
    public void AddChild_NullChild_Throws()
    {
        var parent = new Node();
        Assert.Throws<ArgumentNullException>(() => parent.AddChild(null!));
    }

    [TestMethod]
    public void AddChild_Self_Throws()
    {
        var node = new Node();
        Assert.Throws<InvalidOperationException>(() => node.AddChild(node));
    }

    [TestMethod]
    public void AddChild_DuplicateAdd_DoesNotDuplicate()
    {
        var parent = new Node();
        var child = new Node();

        parent.AddChild(child);
        parent.AddChild(child);

        Assert.HasCount(1, parent.Children);
        Assert.AreSame(parent, child.Parent);
    }

    [TestMethod]
    public void AddChild_ReparentsFromExistingParent()
    {
        var parentA = new Node();
        var parentB = new Node();
        var child = new Node();

        parentA.AddChild(child);
        parentB.AddChild(child);

        Assert.IsEmpty(parentA.Children);
        Assert.HasCount(1, parentB.Children);
        Assert.AreSame(parentB, child.Parent);
    }

    [TestMethod]
    public void AddChild_Reparent_DoesNotInvokeReadyTwice()
    {
        var parentA = new Node();
        var parentB = new Node();
        var child = new Node();
        int readyCalls = 0;
        child.OnReady += _ => readyCalls++;

        parentA.AddChild(child);
        parentB.AddChild(child);

        Assert.AreEqual(1, readyCalls);
    }

    [TestMethod]
    public void RemoveChild_ClearsParentAndFiresExitTree()
    {
        var parent = new Node();
        var child = new Node();
        int exitCalls = 0;
        parent.OnExitTree += _ => exitCalls++;

        parent.AddChild(child);
        bool removed = parent.RemoveChild(child);

        Assert.IsTrue(removed);
        Assert.IsNull(child.Parent);
        Assert.IsEmpty(parent.Children);
        Assert.AreEqual(1, exitCalls);
    }

    [TestMethod]
    public void SetActive_InvokesEnableDisableEventsOnStateChangeOnly()
    {
        var node = new Node();
        int enables = 0;
        int disables = 0;
        node.OnEnable += () => enables++;
        node.OnDisable += () => disables++;

        node.SetActive(false);
        node.SetActive(false);
        node.SetActive(true);
        node.SetActive(true);

        Assert.AreEqual(1, disables);
        Assert.AreEqual(1, enables);
    }
}
