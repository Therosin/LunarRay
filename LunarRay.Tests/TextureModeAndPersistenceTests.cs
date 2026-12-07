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
using LunarRay.Assets;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Persistence;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MoonSharp.Interpreter;

namespace LunarRay.Tests;

[TestClass]
public sealed class TextureModeAndPersistenceTests
{
    [TestMethod]
    public void EntityNode_ResolvesLocalFaceAcrossYaw_AndEnforcesOverridePrecedence()
    {
        var ent = new EntityNode("ent_1", "crate", "Crate");
        ent.SetYaw(0f);
        Assert.AreEqual("top", ent.ResolveLocalFaceFromWorldNormal(Vector3.UnitY));
        Assert.AreEqual("bottom", ent.ResolveLocalFaceFromWorldNormal(-Vector3.UnitY));
        Assert.AreEqual("front", ent.ResolveLocalFaceFromWorldNormal(Vector3.UnitZ));
        Assert.AreEqual("back", ent.ResolveLocalFaceFromWorldNormal(-Vector3.UnitZ));
        Assert.AreEqual("right", ent.ResolveLocalFaceFromWorldNormal(Vector3.UnitX));
        Assert.AreEqual("left", ent.ResolveLocalFaceFromWorldNormal(-Vector3.UnitX));

        // Rotating entity +90 deg around Y maps +X world normal onto +Z local (front)
        ent.SetYaw(90f);
        Assert.AreEqual("front", ent.ResolveLocalFaceFromWorldNormal(Vector3.UnitX));
        Assert.AreEqual("back", ent.ResolveLocalFaceFromWorldNormal(-Vector3.UnitX));
        Assert.AreEqual("left", ent.ResolveLocalFaceFromWorldNormal(Vector3.UnitZ));

        // Precedence: exact face > sides > all > null
        Assert.IsFalse(ent.TryResolveSurfaceOverride("front", out _));
        ent.SetSurfaceOverride("all", new SurfaceTextureOverride("Textures/Blocks/default_stone.png"));
        ent.SetSurfaceOverride("sides", new SurfaceTextureOverride("Textures/Blocks/default_wood.png"));
        ent.SetSurfaceOverride("front", new SurfaceTextureOverride("Textures/Blocks/SM0201/t001.png#5,11@16x16", 0.25f, 0.5f, 2f, 2f, 90f));

        Assert.IsTrue(ent.TryResolveSurfaceOverride("front", out var frontOv));
        Assert.AreEqual("Textures/Blocks/SM0201/t001.png#5,11@16x16", frontOv.Texture);
        Assert.AreEqual(90f, frontOv.RotationDeg);

        Assert.IsTrue(ent.TryResolveSurfaceOverride("left", out var leftOv));
        Assert.AreEqual("Textures/Blocks/default_wood.png", leftOv.Texture);

        Assert.IsTrue(ent.TryResolveSurfaceOverride("top", out var topOv));
        Assert.AreEqual("Textures/Blocks/default_stone.png", topOv.Texture);

        // Clearing exact face falls back to sides, clearing "all" resets everything
        Assert.IsTrue(ent.ClearSurfaceOverride("front"));
        Assert.IsTrue(ent.TryResolveSurfaceOverride("front", out var afterClear));
        Assert.AreEqual("Textures/Blocks/default_wood.png", afterClear.Texture);

        Assert.IsTrue(ent.ClearSurfaceOverride(null));
        Assert.IsNull(ent.SurfaceOverrides);
    }

    [TestMethod]
    public void WorldPersistence_SavesAndReloadsSurfaceOverrides_OnlyWhenModified()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lunarray_tex_persist_{Guid.NewGuid():N}");
        try
        {
            var reg = new WorldContentRegistry();
            reg.RegisterPrefab(new PrefabDefinition
            {
                Id = "test_box",
                Name = "Test Box",
                Kind = "entity",
                Visual = new PrefabVisualSpec { Shape = "box", Texture = "Textures/Blocks/default_stone.png" },
            });
            reg.RegisterPrefab(new PrefabDefinition
            {
                Id = "test_tree",
                Name = "Test Tree",
                Kind = "entity",
                Visual = new PrefabVisualSpec { Model = "Models/Nature/BirchTree_1.obj", Mtl = "Models/Nature/BirchTree.mtl" },
            });

            var mgr1 = new EntityManager(reg, new AccessManager());
            var painted = mgr1.Spawn("test_box", new Vector3(4f, 1f, 8f), yawDeg: 90f, customId: "ent_painted");
            painted.SetSurfaceOverride("top", new SurfaceTextureOverride("Textures/Blocks/default_copper_block.png", 0.125f, 0.25f, 2.0f, 1.5f, 90f));
            painted.SetSurfaceOverride("sides", new SurfaceTextureOverride("Textures/Blocks/SM0201/t001.png#5,11@16x16"));

            var untouched = mgr1.Spawn("test_tree", new Vector3(12f, 1f, 16f), customId: "ent_untouched");
            Assert.IsNull(untouched.SurfaceOverrides);

            var svc1 = new WorldPersistenceService(tempDir, "tex_world");
            svc1.BindRuntime(null, mgr1, null, null, null, null, null);
            Assert.IsTrue(svc1.SaveWorld(out var saveErr), saveErr);

            string entitiesJson = File.ReadAllText(svc1.GetEntitiesPath());
            StringAssert.Contains(entitiesJson, "ent_painted");
            StringAssert.Contains(entitiesJson, "default_copper_block.png");

            // Load into fresh manager + persistence service
            var mgr2 = new EntityManager(reg, new AccessManager());
            var svc2 = new WorldPersistenceService(tempDir, "tex_world");
            svc2.BindRuntime(null, mgr2, null, null, null, null, null);
            Assert.IsTrue(svc2.LoadWorld("tex_world", out var loadErr, reloadChunks: false), loadErr);

            Assert.IsTrue(mgr2.TryGet("ent_painted", out var loadedPainted));
            Assert.IsNotNull(loadedPainted.SurfaceOverrides);
            Assert.IsTrue(loadedPainted.TryResolveSurfaceOverride("top", out var topOv));
            Assert.AreEqual("Textures/Blocks/default_copper_block.png", topOv.Texture);
            Assert.AreEqual(0.125f, topOv.OffsetU, 0.0001f);
            Assert.AreEqual(0.25f, topOv.OffsetV, 0.0001f);
            Assert.AreEqual(2.0f, topOv.ScaleU, 0.0001f);
            Assert.AreEqual(1.5f, topOv.ScaleV, 0.0001f);
            Assert.AreEqual(90f, topOv.RotationDeg, 0.0001f);

            Assert.IsTrue(loadedPainted.TryResolveSurfaceOverride("front", out var sideOv));
            Assert.AreEqual("Textures/Blocks/SM0201/t001.png#5,11@16x16", sideOv.Texture);

            Assert.IsTrue(mgr2.TryGet("ent_untouched", out var loadedUntouched));
            Assert.IsNull(loadedUntouched.SurfaceOverrides);
            Assert.AreEqual("Models/Nature/BirchTree_1.obj", loadedUntouched.VisualModel);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public void TextureModeLua_TogglesScrollsNudgesScalesStampsAndRendersHud()
    {
        LuaMainThread.MarkMainThread();
        string scriptsDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package", "Scripts"));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsDir));

        var reg = new WorldContentRegistry();
        reg.RegisterPrefab(new PrefabDefinition
        {
            Id = "lamp",
            Name = "Indicator Lamp",
            Kind = "entity",
            Visual = new PrefabVisualSpec { Shape = "box", Texture = "Textures/Devices/lamp_off.png" },
        });
        var mgr = new EntityManager(reg, new AccessManager());
        var targetA = mgr.Spawn("lamp", new Vector3(0f, 0f, 5f), customId: "ent_a");
        var targetB = mgr.Spawn("lamp", new Vector3(3f, 0f, 5f), customId: "ent_b");

        using var lua = new LuaState();
        lua.RegisterType<EntityLuaHandle>();
        var handleA = new EntityLuaHandle(targetA, mgr);
        var handleB = new EntityLuaHandle(targetB, mgr);
        lua.RegisterFunction("TestHelpers.GetTargetA", new Func<EntityLuaHandle>(() => handleA));
        lua.RegisterFunction("TestHelpers.GetTargetB", new Func<EntityLuaHandle>(() => handleB));

        var result = lua.Global.DoString("""
            local UI = require("lib.LunarUI")
            local TextureMode = require("Core.Build.TextureMode")
            local TextureModeHud = require("GUI.TextureModeHud")

            local addedRoots = {}
            Screen = {
                AddRoot = function(r) table.insert(addedRoots, r); return r end,
                RemoveRoot = function() end,
                IsCursorUnlocked = function() return false end,
                IsPointerOverUI = function() return false end,
            }
            Assets = {
                List = function(_prefix)
                    return {
                        "Textures/Blocks/default_stone.png",
                        "Textures/Blocks/default_wood.png",
                        "Textures/Blocks/default_wood_nrm.png", -- must be filtered out
                        "Textures/Devices/lamp_off.png",
                        "Textures/Devices/switch_off.png",
                    }
                end,
            }

            local keys = {}
            local wheel = 0
            Input = {
                GetRawKeyState = function(chord)
                    local st = keys[chord]
                    return st or { isDown = false, wasPressedThisFrame = false, wasReleasedThisFrame = false }
                end,
                GetMouseWheel = function() return wheel end,
                Suppress = { IsActive = function() return false end },
            }

            local currentTarget = TestHelpers.GetTargetA()
            local currentNormal = { 0, 1, 0 } -- top
            World = {
                IsEditMode = function() return false end,
                RaycastFromCamera = function()
                    return {
                        kind = "entity",
                        entity = currentTarget,
                        normalX = currentNormal[1],
                        normalY = currentNormal[2],
                        normalZ = currentNormal[3],
                    }
                end,
            }

            TextureMode.Init("player:Player01")
            assert(not TextureMode.IsActive(), "Should start inactive")

            -- Toggle on with T
            keys["T"] = { isDown = true, wasPressedThisFrame = true }
            TextureMode.Update()
            keys["T"] = nil
            assert(TextureMode.IsActive(), "Expected T to activate TextureMode")
            assert(TextureModeHud._root.visible == true, "Expected HUD visible when active")

            -- Scroll +1 in Textures/Blocks -> switches to second texture & paints 'top' on entity A
            wheel = -1
            TextureMode.Update()
            wheel = 0
            local ovTop = currentTarget:GetSurfaceOverride("top")
            assert(ovTop ~= nil and ovTop.texture == "Textures/Blocks/default_wood.png",
                "Expected scroll wheel to live-paint default_wood.png onto top, got " .. tostring(ovTop and ovTop.texture))

            -- Nudge Right + AdjustScale PageUp + Rotate R
            keys["Right"] = { isDown = true, wasPressedThisFrame = true }
            keys["PageUp"] = { isDown = true, wasPressedThisFrame = true }
            keys["R"] = { isDown = true, wasPressedThisFrame = true }
            TextureMode.Update()
            keys["Right"], keys["PageUp"], keys["R"] = nil, nil, nil

            ovTop = currentTarget:GetSurfaceOverride("top")
            assert(math.abs(ovTop.offsetU - 0.0625) < 0.001, "Expected offsetU=0.0625")
            assert(math.abs(ovTop.scaleU - 1.125) < 0.001, "Expected scaleU=1.125")
            assert(ovTop.rotationDeg == 90, "Expected rotationDeg=90")

            -- Switch scope to 'all' (face -> sides -> all)
            assert(TextureMode.CycleScope() == "sides")
            assert(TextureMode.CycleScope() == "all")

            -- Point at Entity B front, eyedropper from A first, then stamp onto B
            assert(TextureMode.Eyedropper() == true)
            currentTarget = TestHelpers.GetTargetB()
            currentNormal = { 0, 0, 1 }
            keys["MouseLeft"] = { isDown = true, wasPressedThisFrame = true }
            TextureMode.Update()
            keys["MouseLeft"] = nil

            local bAll = currentTarget:GetSurfaceOverride("all")
            assert(bAll ~= nil and bAll.texture == "Textures/Blocks/default_wood.png" and bAll.rotationDeg == 90,
                "Expected LMB stamp onto Entity B 'all' slot")

            -- Render LunarUI HUD frame to verify layout & image bounds
            local drawn = {}
            local renderer = {
                fill = function() end,
                border = function() end,
                text = function() end,
                measure = function(s, sz) return #(tostring(s or "")) * math.floor((sz or 14) * 0.6) end,
                image = function(spec, r)
                    assert(r.width > 0 and r.height > 0, "HUD thumbnail must have positive size")
                    table.insert(drawn, spec)
                end,
                clip = function() return true end,
                unclip = function() end,
            }
            local ctx = UI.Context({ renderer = renderer })
            ctx:Frame(addedRoots, { x = 0, y = 0, width = 1280, height = 720 }, { x = 640, y = 360, down = false, wheel = 0, keys = {}, text = "" })
            assert(#drawn == 1 and drawn[1] == "Textures/Blocks/default_wood.png", "Expected HUD thumbnail rendered")

            -- Backspace resets Entity B back to default
            keys["Backspace"] = { isDown = true, wasPressedThisFrame = true }
            TextureMode.Update()
            keys["Backspace"] = nil
            assert(currentTarget:GetSurfaceOverride("all") == nil, "Expected Backspace to reset overrides")
            return true
            """, "test_texture_mode.lua");

        Assert.IsTrue(result.Boolean);
    }

    [TestMethod]
    public void VoxelGridEntity_SupportsSurfaceOverridesAndBumpsMeshRevisionOnVoxelEdits()
    {
        var reg = new WorldContentRegistry();
        reg.RegisterBlock(new BlockDefinition { Id = "wood", Name = "Timber Block" });
        var mgr = new EntityManager(reg, new AccessManager());

        var gridEnt = mgr.SpawnBuildableGrid(
            "wood",
            Vector3.Zero,
            voxelScale: 0.5f,
            customName: "Timber Block Grid",
            customId: "timber_grid_1");

        Assert.IsNotNull(gridEnt.VoxelGrid);
        long initialRev = gridEnt.VoxelGrid.MeshRevision;

        gridEnt.SetSurfaceOverride("top", new SurfaceTextureOverride("Textures/Blocks/bones_front.png", 0.25f, 0.5f, 1.5f, 1.5f, 90f));
        gridEnt.SetSurfaceOverride("sides", new SurfaceTextureOverride("Textures/Blocks/default_stone_brick.png"));

        Assert.IsTrue(gridEnt.TryResolveSurfaceOverride("top", out var topOv));
        Assert.AreEqual("Textures/Blocks/bones_front.png", topOv.Texture);
        Assert.AreEqual(90f, topOv.RotationDeg);

        Assert.IsTrue(gridEnt.TryResolveSurfaceOverride("front", out var sideOv));
        Assert.AreEqual("Textures/Blocks/default_stone_brick.png", sideOv.Texture);

        var cpuMesh = gridEnt.VoxelGrid.BuildCpuMesh(reg);
        Assert.IsGreaterThan(0, cpuMesh.TotalTriangleCount, "Expected VoxelGrid CPU mesh to contain triangles for Texture Mode face partitioning.");

        var nextCell = new VoxelGridCell(gridEnt.VoxelGrid.AnchorCell.X + 1, gridEnt.VoxelGrid.AnchorCell.Y, gridEnt.VoxelGrid.AnchorCell.Z);
        Assert.IsTrue(gridEnt.VoxelGrid.PlaceVoxel(nextCell, new BrushSpec(1, "Wood", "wood")));
        Assert.IsGreaterThan(initialRev, gridEnt.VoxelGrid.MeshRevision, "Expected voxel placement to bump MeshRevision so cached SurfaceOverride meshes rebuild.");

        Assert.IsTrue(gridEnt.ClearSurfaceOverride(null));
        Assert.IsNull(gridEnt.SurfaceOverrides);
    }

    [TestMethod]
    public void AssetLoaderBindLua_AssetsListReturnsLuaTable_CompatibleWithIpairsAndTextureMode()
    {
        LuaMainThread.MarkMainThread();
        string packageRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "package"));
        string tempAssets = Path.Combine(Path.GetTempPath(), $"lunarray_assets_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(tempAssets, "Textures", "Blocks"));
        Directory.CreateDirectory(Path.Combine(tempAssets, "Textures", "Wood"));
        File.WriteAllBytes(Path.Combine(tempAssets, "Textures", "Blocks", "stone.png"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(tempAssets, "Textures", "Wood", "planks.png"), Array.Empty<byte>());

        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", tempAssets));
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", Path.Combine(packageRoot, "Scripts")));

        try
        {
            using var lua = new LuaState();
            Assert.IsTrue(AssetLoader.BindLua(lua));

            var res = lua.Global.DoString("""
                local list = Assets.List("Textures")
                assert(type(list) == "table", "Expected Assets.List to return a Lua table, got " .. type(list))
                local n = 0
                for _, _ in ipairs(list) do n = n + 1 end
                assert(n > 0, "Expected Assets.List('Textures') to enumerate files")

                Screen = { AddRoot = function(r) return r end, RemoveRoot = function() end }
                local TextureMode = require("Core.Build.TextureMode")
                TextureMode.Init("player:Player01")
                assert(#TextureMode._folders > 0 and TextureMode.GetCurrentTexture() ~= "", "Expected TextureMode to discover real Assets textures")
                return n
                """, "test_assets_list_table.lua");

            Assert.IsGreaterThan(0, (int)res.Number);
        }
        finally
        {
            string realAssets = Path.Combine(packageRoot, "Assets");
            if (Directory.Exists(realAssets))
                LuaFSBinder.MountVFS(new VirtualFileSystem("assets", realAssets));
            if (Directory.Exists(tempAssets))
                Directory.Delete(tempAssets, recursive: true);
        }
    }
}
