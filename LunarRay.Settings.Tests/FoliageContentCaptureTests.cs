using System.Reflection;
using LunarRay.Core.Mesher;
using LunarRay.Core.World.Content;

namespace LunarRay.Settings.Tests;

/// <summary>
/// The renderer freezes foliage scatter definitions when it is built. Workers must observe exactly
/// the definitions described by the captured fingerprint, so later registry mutation may neither
/// change the scatter used for an in-flight build nor silently alias a cache key.
/// </summary>
[TestClass]
public sealed class FoliageContentCaptureTests
{
    [TestMethod]
    public void CaptureIsImmutableAfterRegistryMutation()
    {
        var registry = new WorldContentRegistry();
        var cover = new CoverDefinition
        {
            Id = "grass",
            Foliage =
            [
                new FoliageScatterEntry { Texture = "tex/grass", Weight = 1f, MinScale = 0.5f, MaxScale = 1.5f },
            ],
        };
        AddCover(registry, cover);

        var capture = Capture(registry);
        string fingerprint = Fingerprint(capture);

        Assert.IsTrue(capture.TryGetScatter("grass", out var before));
        Assert.AreEqual(1, before.Count);
        Assert.AreEqual("tex/grass", before[0].Texture);
        Assert.AreEqual(1f, before[0].Weight);
        Assert.AreEqual(0.5f, before[0].MinScale);
        Assert.AreEqual(1.5f, before[0].MaxScale);

        // Mutate the live registry backing definitions after capture.
        cover.Foliage.Clear();
        cover.Foliage.Add(new FoliageScatterEntry { Texture = "tex/shrub", Weight = 4f, MinScale = 2f, MaxScale = 3f });

        Assert.IsTrue(capture.TryGetScatter("grass", out var after));
        Assert.AreEqual(1, after.Count);
        Assert.AreEqual("tex/grass", after[0].Texture);
        Assert.AreEqual(1f, after[0].Weight);
        Assert.AreEqual(fingerprint, Fingerprint(capture), "A frozen capture must keep its fingerprint.");

        // A fresh capture reflects the mutation, so the owner can invalidate and re-key products.
        var recaptured = Capture(registry);
        Assert.IsTrue(recaptured.TryGetScatter("grass", out var refreshed));
        Assert.AreEqual("tex/shrub", refreshed[0].Texture);
        Assert.AreNotEqual(fingerprint, Fingerprint(recaptured));
    }

    [TestMethod]
    public void CaptureIgnoresCoversWithoutResolvableTextures()
    {
        var registry = new WorldContentRegistry();
        AddCover(registry, new CoverDefinition
        {
            Id = "empty",
            Foliage =
            [
                new FoliageScatterEntry { Texture = null },
                new FoliageScatterEntry { Texture = "  " },
            ],
        });

        var capture = Capture(registry);
        Assert.IsFalse(capture.TryGetScatter("empty", out var entries));
        Assert.AreEqual(0, entries.Count);
        Assert.IsFalse(capture.TryGetScatter(null, out _));
    }

    private static void AddCover(WorldContentRegistry registry, CoverDefinition cover)
    {
        var field = typeof(WorldContentRegistry).GetField("_covers",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.IsNotNull(field);
        var covers = (Dictionary<string, CoverDefinition>)field.GetValue(registry)!;
        covers[cover.Id] = cover;
    }

    private static IFoliageContent Capture(WorldContentRegistry registry)
    {
        var type = CaptureType();
        var ctor = type.GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null, [typeof(WorldContentRegistry)], modifiers: null);
        Assert.IsNotNull(ctor, "RegistryFoliageContent(WorldContentRegistry) capture constructor is required.");
        return (IFoliageContent)ctor.Invoke([registry]);
    }

    private static string Fingerprint(IFoliageContent capture)
    {
        var method = CaptureType().GetMethod("Fingerprint",
            BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
        Assert.IsNotNull(method, "RegistryFoliageContent.Fingerprint() is required.");
        return (string)method.Invoke(capture, null)!;
    }

    // The capture type is private to the graphics-dependent renderer, so it is reached by name
    // rather than by widening renderer internals just for tests.
    private static Type CaptureType()
    {
        var renderer = typeof(WorldContentRegistry).Assembly
            .GetType("LunarRay.Core.Renderer.TerrainSurfaceRenderer");
        Assert.IsNotNull(renderer, "TerrainSurfaceRenderer type not found.");
        var nested = renderer.GetNestedType("RegistryFoliageContent", BindingFlags.NonPublic);
        Assert.IsNotNull(nested, "TerrainSurfaceRenderer.RegistryFoliageContent type not found.");
        return nested;
    }
}
