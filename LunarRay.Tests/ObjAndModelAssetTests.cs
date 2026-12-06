/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Rendering;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Raylib_cs;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace LunarRay.Tests;

[TestClass]
public sealed class ObjAndModelAssetTests
{
    private static string GetNatureDir()
        => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Assets", "Models", "Nature"));

    [TestMethod]
    public void NaturePack_HasCollapsedCanonicalMtls_AndAll150ObjsParseWithOneVertexColorBatch()
    {
        string natureDir = GetNatureDir();
        Assert.IsTrue(Directory.Exists(natureDir), $"Missing Nature models dir: {natureDir}");

        string[] objFiles = Directory.GetFiles(natureDir, "*.obj").OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();
        string[] mtlFiles = Directory.GetFiles(natureDir, "*.mtl").OrderBy(static p => p, StringComparer.OrdinalIgnoreCase).ToArray();

        Assert.HasCount(150, objFiles, "Expected all 150 Nature .obj models.");
        Assert.HasCount(41, mtlFiles, "Expected duplicated Nature .mtl files collapsed to 41 canonical family MTLs.");
        Assert.IsTrue(File.Exists(Path.Combine(natureDir, "BirchTree_Autumn.mtl")), "Expected canonical BirchTree_Autumn.mtl.");

        foreach (string objPath in objFiles)
        {
            string objText = File.ReadAllText(objPath);
            var parsed = ObjModelLoader.ParseObj(
                objText,
                natureDir,
                textReader: p => File.Exists(p) ? File.ReadAllText(p) : null);

            Assert.IsGreaterThan(0, parsed.RawFaceCount, $"OBJ had no faces: {Path.GetFileName(objPath)}");
            Assert.IsTrue(parsed.IsCollapsedVertexColor, $"Expected untextured Nature OBJ to collapse into single vertex-color batch: {Path.GetFileName(objPath)}");
            Assert.HasCount(1, parsed.SubMeshes, $"Expected 1 sub-mesh for {Path.GetFileName(objPath)}");
            Assert.IsGreaterThan(0, parsed.SubMeshes[0].TriangleCount);

            var span = parsed.BoundsMax - parsed.BoundsMin;
            Assert.IsTrue(span.X > 0f && span.Y > 0f && span.Z > 0f, $"Degenerate bounds on {Path.GetFileName(objPath)}");
        }
    }

    [TestMethod]
    public void ObjModelLoader_SupportsMaterialOverrides_AndDeduplicatesTexturedMtls()
    {
        string mtl = """
            newmtl Bark.001
            Kd 0.20 0.10 0.05
            newmtl Leaves.001
            Kd 0.10 0.60 0.15
            newmtl CrateA
            Kd 1.0 1.0 1.0
            map_Kd Textures/Crate.png
            newmtl CrateA.001
            Kd 1.0 1.0 1.0
            map_Kd Textures/Crate.png
            """;

        string obj = """
            mtllib test.mtl
            v 0 0 0
            v 1 0 0
            v 1 1 0
            v 0 1 0
            vt 0 0
            vt 1 0
            vt 1 1
            vt 0 1
            usemtl Bark.001
            f 1/1 2/2 3/3
            usemtl Leaves.002
            f 1/1 3/3 4/4
            usemtl CrateA
            f 1/1 2/2 3/3
            usemtl CrateA.001
            f 1/1 3/3 4/4
            """;

        var overrides = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
        {
            ["Leaves"] = new Color(220, 110, 30, 255),
        };

        var parsed = ObjModelLoader.ParseObj(
            obj,
            "Models/Test",
            materialColorOverrides: overrides,
            textReader: _ => mtl);

        // 2 untextured faces collapse into 1 vertex-color batch; 2 identical textured materials deduplicate into 1 textured batch.
        Assert.HasCount(2, parsed.SubMeshes);
        var vcBatch = parsed.SubMeshes.Single(static m => m.MaterialKey == ObjModelLoader.CollapsedVertexColorKey);
        Assert.AreEqual(2, vcBatch.TriangleCount);
        // Second triangle uses Leaves override color (220, 110, 30, 255)
        int tri2Offset = 3 * 4;
        Assert.AreEqual(220, vcBatch.Colors[tri2Offset + 0]);
        Assert.AreEqual(110, vcBatch.Colors[tri2Offset + 1]);
        Assert.AreEqual(30, vcBatch.Colors[tri2Offset + 2]);

        var texBatch = parsed.SubMeshes.Single(static m => m.MaterialKey != ObjModelLoader.CollapsedVertexColorKey);
        Assert.AreEqual("Textures/Crate.png", texBatch.DiffuseMapPath);
        Assert.AreEqual(2, texBatch.TriangleCount);
    }

    [TestMethod]
    public void ModelAssetCache_RecognizesStaticAndAnimatedModelExtensions()
    {
        Assert.IsTrue(ModelAssetCache.IsSupportedModelExtension("Models/Nature/BirchTree_1.obj"));
        Assert.IsTrue(ModelAssetCache.IsSupportedModelExtension("Models/Props/Tree.GLB"));
        Assert.IsTrue(ModelAssetCache.IsSupportedModelExtension("Models/Characters/Bot.gltf"));
        Assert.IsTrue(ModelAssetCache.IsSupportedModelExtension("Models/Characters/Bot.iqm"));
        Assert.IsTrue(ModelAssetCache.IsSupportedModelExtension("Models/Characters/Bot.m3d"));
        Assert.IsFalse(ModelAssetCache.IsSupportedModelExtension("Models/Props/boulder.yml"));

        Assert.IsFalse(ModelAssetCache.SupportsAnimations("Models/Nature/BirchTree_1.obj"));
        Assert.IsTrue(ModelAssetCache.SupportsAnimations("Models/Characters/Bot.glb"));
        Assert.IsTrue(ModelAssetCache.SupportsAnimations("Models/Characters/Bot.gltf"));

        // Headless stub load for GLB succeeds cleanly without a GPU window
        var glbStub = ModelAssetCache.Shared.GetOrLoad("Models/Characters/Bot.glb", ensureGpu: false);
        Assert.IsNotNull(glbStub);
        Assert.IsFalse(glbStub.IsObjFormat);
        Assert.AreEqual(0, glbStub.AnimationCount);
        Assert.IsFalse(glbStub.TryApplyAnimationFrame(0, 0));
    }

    [TestMethod]
    public void PrefabVisualSpec_DeserializesModelOverrides_AndAppliesToSpawnedEntity()
    {
        string yaml = """
            id: birch_autumn_prop
            name: Autumn Birch
            kind: entity
            solid: true
            visual:
              model: Models/Nature/BirchTree_Autumn_1.obj
              mtl: Models/Nature/BirchTree_Autumn.mtl
              scale: [1.5, 1.5, 1.5]
              offset: [0.0, 0.25, 0.0]
              materialColors:
                Orange: [235, 120, 40, 255]
            """;

        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var prefab = deserializer.Deserialize<PrefabDefinition>(yaml);

        var reg = new WorldContentRegistry();
        reg.RegisterPrefab(prefab);
        var mgr = new EntityManager(reg, new AccessManager());

        // Spawn with OBJ mounted in cwd/package/Assets
        string origCwd = Directory.GetCurrentDirectory();
        string repoRoot = Path.GetFullPath(Path.Combine(GetNatureDir(), "..", "..", "..", ".."));
        Directory.SetCurrentDirectory(repoRoot);
        try
        {
            var entity = mgr.Spawn("birch_autumn_prop", new Vector3(10f, 5f, 12f), yawDeg: 45f);
            Assert.AreEqual("Models/Nature/BirchTree_Autumn_1.obj", entity.VisualModel);
            Assert.AreEqual("Models/Nature/BirchTree_Autumn.mtl", entity.VisualMtlOverride);
            Assert.IsFalse(entity.DrawWireframeBorder);
            Assert.AreEqual(new Vector3(1.5f, 1.5f, 1.5f), entity.VisualScale);
            Assert.AreEqual(new Vector3(0f, 0.25f, 0f), entity.VisualOffset);
            Assert.IsNotNull(entity.VisualMaterialColors);
            Assert.AreEqual(235, entity.VisualMaterialColors["Orange"].R);
            // LocalSize auto-computed from scaled OBJ bounds (> 1m tall tree)
            Assert.IsGreaterThan(2.0f, entity.LocalSize.Y);
        }
        finally
        {
            Directory.SetCurrentDirectory(origCwd);
        }
    }
}
