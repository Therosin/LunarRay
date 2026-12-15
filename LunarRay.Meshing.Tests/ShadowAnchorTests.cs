using System.Numerics;
using LunarRay.Core.Renderer;

[TestClass]
public class ShadowAnchorTests
{
    [TestMethod]
    public void SmallStepsDoNotReposition()
    {
        var right = Vector3.UnitX;
        var lightUp = Vector3.UnitY;
        var dir = Vector3.UnitZ;
        float span = 100f;
        float texel = span / 256f;
        var anchor = ShadowAnchorMath.SnapAnchor(Vector3.Zero, right, lightUp, dir, texel);
        // many small forward steps inside guard
        for (int i = 0; i < 10; i++)
        {
            var cam = new Vector3(0, 0, i * 0.5f);
            Assert.IsFalse(ShadowAnchorMath.ShouldRepositionAnchor(cam, anchor, right, lightUp, dir, span, texel, 100f));
        }
    }

    [TestMethod]
    public void CrossingGuardRepositions()
    {
        var right = Vector3.UnitX;
        var lightUp = Vector3.UnitY;
        var dir = Vector3.UnitZ;
        float span = 100f;
        float texel = span / 256f;
        var anchor = ShadowAnchorMath.SnapAnchor(Vector3.Zero, right, lightUp, dir, texel);
        var cam = new Vector3(0, 0, 100f); // depthGuard 100 -> > depthGuard? equal not >; use 101
        cam = new Vector3(0, 0, 101f);
        Assert.IsTrue(ShadowAnchorMath.ShouldRepositionAnchor(cam, anchor, right, lightUp, dir, span, texel, 100f));
    }

    [TestMethod]
    public void RepositionedAnchorTexelAligned()
    {
        var right = Vector3.UnitX;
        var lightUp = Vector3.UnitY;
        var dir = Vector3.UnitZ;
        float span = 100f;
        float texel = span / 256f;
        var cam = new Vector3(3.7f, -2.3f, 5.1f);
        var anchor = ShadowAnchorMath.SnapAnchor(cam, right, lightUp, dir, texel);
        // projections should be multiples of texel
        float r = Vector3.Dot(anchor, right);
        float u = Vector3.Dot(anchor, lightUp);
        float d = Vector3.Dot(anchor, dir);
        Assert.AreEqual(0f, r % texel, 1e-4f);
        Assert.AreEqual(0f, u % texel, 1e-4f);
        Assert.AreEqual(0f, d % texel, 1e-4f);
    }
}