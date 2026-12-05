using System.Reflection;
using LunarRay.Core.World;

namespace LunarRay.Tests;

[TestClass]
public sealed class BiomeMacroWorldTemplateFlagsTests
{
    [TestMethod]
    public void PlaceTemplate_DotCellIsFixed_WhenForceOceanGenerationEnabled()
    {
        var template = new ParsedTemplateAsset
        {
            Name = "forced",
            Size = 2,
            ForceOceanGeneration = true,
            Symbols = ["." , "1", "1", "1"],
        };

        var (symbols, mask) = InvokePlaceTemplate(template);

        Assert.AreEqual(".", symbols[0]);
        Assert.IsTrue(mask[0], "Ocean symbol should be fixed when force_ocean_generation=true.");
        Assert.IsTrue(mask[1]);
        Assert.IsTrue(mask[2]);
        Assert.IsTrue(mask[3]);
    }

    [TestMethod]
    public void PlaceTemplate_DotCellIsNotFixed_WhenForceOceanGenerationDisabled()
    {
        var template = new ParsedTemplateAsset
        {
            Name = "soft",
            Size = 2,
            ForceOceanGeneration = false,
            Symbols = [".", "1", "1", "1"],
        };

        var (symbols, mask) = InvokePlaceTemplate(template);

        Assert.AreEqual(".", symbols[0]);
        Assert.IsFalse(mask[0], "Ocean symbol should remain unresolved when force_ocean_generation=false.");
        Assert.IsTrue(mask[1]);
        Assert.IsTrue(mask[2]);
        Assert.IsTrue(mask[3]);
    }

    private static (string[] Symbols, bool[] Mask) InvokePlaceTemplate(ParsedTemplateAsset template)
    {
        string[] symbols = new string[4];
        bool[] fixedMask = new bool[4];

        var method = typeof(BiomeMacroWorld).GetMethod(
            "PlaceTemplate",
            BindingFlags.Static | BindingFlags.NonPublic);

        Assert.IsNotNull(method, "Expected private PlaceTemplate method to exist.");

        method.Invoke(null, [symbols, fixedMask, 2, 0, 0, template, 0, false]);
        return (symbols, fixedMask);
    }
}
