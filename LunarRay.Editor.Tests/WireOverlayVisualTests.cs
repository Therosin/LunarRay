using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.World.Content;
using LunarRay.Lua;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class WireOverlayVisualTests
{
    [TestMethod]
    public void IlluminationFieldIsContinuousAndSmoothAcrossLength()
    {
        ReadOnlySpan<Vector4> packet = [new Vector4(0.55f, 0.16f, 1.35f, 0f)];

        const int samples = 200;
        float prev = WireOverlayRenderer.EvaluateIllumination(0f, active: true, wavePhase: 0.4f, traffic: 0.5f, wireSeed: 1.1f, packet);
        float maxStep = 0f;
        float minVal = prev;
        float maxVal = prev;

        for (int i = 1; i <= samples; i++)
        {
            float t = (float)i / samples;
            float cur = WireOverlayRenderer.EvaluateIllumination(t, active: true, wavePhase: 0.4f, traffic: 0.5f, wireSeed: 1.1f, packet);
            maxStep = MathF.Max(maxStep, MathF.Abs(cur - prev));
            minVal = MathF.Min(minVal, cur);
            maxVal = MathF.Max(maxVal, cur);
            prev = cur;
        }

        Assert.IsTrue(minVal >= 0.68f, $"Active wire floor dropped below 0.68 ({minVal})");
        Assert.IsTrue(maxVal > 1.5f, $"Packet should smoothly elevate peak illumination ({maxVal})");
        Assert.IsTrue(maxStep < 0.22f, $"Expected smooth continuous illumination without jumps, saw maxStep={maxStep}");
    }

    [TestMethod]
    public void ActiveWireTrafficControlsModulationRangeWithoutDroppingFloor()
    {
        float lowMin = float.MaxValue, lowMax = float.MinValue;
        float highMin = float.MaxValue, highMax = float.MinValue;

        for (int i = 0; i <= 100; i++)
        {
            float t = i / 100f;
            float low = WireOverlayRenderer.EvaluateIllumination(t, active: true, wavePhase: 0.2f, traffic: 0.0f, wireSeed: 0f, ReadOnlySpan<Vector4>.Empty);
            float high = WireOverlayRenderer.EvaluateIllumination(t, active: true, wavePhase: 0.2f, traffic: 1.0f, wireSeed: 0f, ReadOnlySpan<Vector4>.Empty);

            lowMin = MathF.Min(lowMin, low);
            lowMax = MathF.Max(lowMax, low);
            highMin = MathF.Min(highMin, high);
            highMax = MathF.Max(highMax, high);
        }

        Assert.IsTrue(lowMin >= 0.68f && highMin >= 0.68f);
        float lowRange = lowMax - lowMin;
        float highRange = highMax - highMin;
        Assert.IsTrue(lowRange > 0.04f && lowRange < 0.16f, $"Low traffic range should be subtle ({lowRange})");
        Assert.IsTrue(highRange > lowRange * 1.6f, $"High traffic should visibly increase modulation ({highRange} vs {lowRange})");
    }

    [TestMethod]
    public void PacketProfilePeaksAtHeadAndScalesWithBurstAndTail()
    {
        ReadOnlySpan<Vector4> single = [new Vector4(0.6f, 0.16f, 1.0f, 0f)];
        ReadOnlySpan<Vector4> burst = [new Vector4(0.6f, 0.30f, 2.0f, 0f)];

        float ahead = WireOverlayRenderer.EvaluateIllumination(0.64f, active: false, 0f, 0f, 0f, single);
        float head = WireOverlayRenderer.EvaluateIllumination(0.60f, active: false, 0f, 0f, 0f, single);
        float midTail = WireOverlayRenderer.EvaluateIllumination(0.50f, active: false, 0f, 0f, 0f, single);
        float farBehind = WireOverlayRenderer.EvaluateIllumination(0.35f, active: false, 0f, 0f, 0f, single);

        Assert.IsTrue(head > ahead && head > midTail && midTail > farBehind,
            $"Expected peak at head ({head}) tapering both ahead ({ahead}) and behind ({midTail} -> {farBehind})");
        Assert.AreEqual(0f, farBehind, 0.001f);

        float burstHead = WireOverlayRenderer.EvaluateIllumination(0.60f, active: false, 0f, 0f, 0f, burst);
        float burstTail = WireOverlayRenderer.EvaluateIllumination(0.35f, active: false, 0f, 0f, 0f, burst);
        Assert.IsTrue(burstHead > head * 1.8f);
        Assert.IsTrue(burstTail > 0.05f, "Longer burst tail should still glow smoothly at t=0.35");

        float idle = WireOverlayRenderer.EvaluateIllumination(0.5f, active: false, 0f, 0f, 0f, ReadOnlySpan<Vector4>.Empty);
        Assert.AreEqual(0f, idle);
    }

    [TestMethod]
    public void WireOverlayRendererLifecycleAndSelectionWork()
    {
        LuaMainThread.MarkMainThread();
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition { Id = "box", Name = "Box", Kind = "entity" });

        using var lua = new LuaState();
        var access = new AccessManager();
        var entities = new EntityManager(registry, access, lua: lua);
        var io = new IONetworkManager(entities, access, lua, logicTickHz: 20f);
        using var overlay = new WireOverlayRenderer(io, entities);

        var a = entities.Spawn("box", Vector3.Zero, customId: "node_a");
        var b = entities.Spawn("box", new Vector3(3f, 0f, 0f), customId: "node_b");

        overlay.Show([a.EntityId, b.EntityId, "missing_id"]);
        Assert.IsTrue(overlay.IsVisible);
        Assert.AreEqual(2, overlay.VisibleEntityCount);
        Assert.IsTrue(overlay.Contains(a.EntityId));
        Assert.IsFalse(overlay.Contains("missing_id"));

        overlay.SelectedSourceEntityId = a.EntityId;
        Assert.AreEqual(a.EntityId, overlay.SelectedSourceEntityId);

        overlay.Clear();
        Assert.IsFalse(overlay.IsVisible);
        Assert.AreEqual(0, overlay.VisibleEntityCount);
    }
}
