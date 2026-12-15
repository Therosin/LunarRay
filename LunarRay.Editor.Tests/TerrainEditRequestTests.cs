using System.Text.Json;
using LunarRay.Core.Networking;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class TerrainEditRequestTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public void LegacyPlaceBreakPayloadsRemainCompatible()
    {
        var request = JsonSerializer.Deserialize<ServerWorldHost.TerrainEditRequest>(
            """{"action":"place","depth":4,"blockId":"stone"}""", Web);

        Assert.IsNotNull(request);
        Assert.AreEqual("place", request.Action);
        Assert.AreEqual(4, request.Depth);
        Assert.AreEqual("stone", request.BlockId);
        Assert.IsNull(request.ResourceId);
        Assert.IsNull(request.EffectId);
        Assert.IsFalse(request.SingleFace);
        Assert.AreEqual(0f, request.Delta);
        Assert.IsNull(request.Corner);
    }

    [TestMethod]
    public void EditorOperationPayloadsRoundTrip()
    {
        var original = new ServerWorldHost.TerrainEditRequest(
            Action: "push_corner",
            Depth: 5,
            BlockId: "stone",
            ResourceId: null,
            CoverId: null,
            EffectId: null,
            SingleFace: false,
            Delta: 0f,
            DeltaX: 0.125f,
            DeltaY: -0.25f,
            DeltaZ: 0.5f,
            Corner: "TopLeftFront");

        string json = JsonSerializer.Serialize(original, Web);
        var restored = JsonSerializer.Deserialize<ServerWorldHost.TerrainEditRequest>(json, Web);

        Assert.IsNotNull(restored);
        Assert.AreEqual(original.Action, restored.Action);
        Assert.AreEqual(original.Depth, restored.Depth);
        Assert.AreEqual(original.BlockId, restored.BlockId);
        Assert.AreEqual(original.DeltaX, restored.DeltaX, 1e-6f);
        Assert.AreEqual(original.DeltaY, restored.DeltaY, 1e-6f);
        Assert.AreEqual(original.DeltaZ, restored.DeltaZ, 1e-6f);
        Assert.AreEqual(original.Corner, restored.Corner);
    }
}
