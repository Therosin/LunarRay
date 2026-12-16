using System.Numerics;
using LunarRay.Core.World;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class VoxelRelightingTests
{
    [TestMethod]
    public unsafe void BatchSamplingReportsChangedBuffersIndependently()
    {
        var engine = new VoxelLightEngine(_ => null, _ => 0);
        float[] positions = [1, 2, 3];
        float[] normals = [0, 1, 0];
        float[] light = [0, 0];
        byte[] colors = [0, 0, 0, 0];
        fixed (float* p = positions, n = normals, l = light)
        fixed (byte* c = colors)
        {
            var first = engine.SampleBatchVertices(Vector3.Zero, p, n, 1, l, c, 100, 150, 200, 250, null);
            Assert.AreEqual((true, true), first);
            Assert.AreEqual(1f, light[0]);
            CollectionAssert.AreEqual(new byte[] { 100, 150, 200, 250 }, colors);

            Assert.AreEqual((false, false), engine.SampleBatchVertices(Vector3.Zero, p, n, 1, l, c, 100, 150, 200, 250, null));
            colors[0] = 0;
            Assert.AreEqual((true, false), engine.SampleBatchVertices(Vector3.Zero, p, n, 1, l, c, 100, 150, 200, 250, null));
            light[1] = 1;
            Assert.AreEqual((false, true), engine.SampleBatchVertices(Vector3.Zero, p, n, 1, l, c, 100, 150, 200, 250, null));
            Assert.AreEqual((false, false), engine.SampleBatchVertices(Vector3.Zero, p, n, 0, l, c, 100, 150, 200, 250, null));
        }
    }
}
