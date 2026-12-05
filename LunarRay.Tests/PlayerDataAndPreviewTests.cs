/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.Numerics;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class PlayerDataAndPreviewTests
{
    private readonly List<string> _tempDirs = [];

    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestCleanup]
    public void Cleanup()
    {
        foreach (var d in _tempDirs)
        {
            try
            {
                if (Directory.Exists(d))
                    Directory.Delete(d, recursive: true);
            }
            catch { }
        }
        _tempDirs.Clear();
    }

    private string CreateTempDir(string name)
    {
        string path = Path.Combine(Path.GetTempPath(), $"LunarRay_{name}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [TestMethod]
    public void PlayerDataStore_SupportsNamespacedCrudPatchListenersAndFullSaveLoadRoundTrip()
    {
        string dataDir = CreateTempDir("playerdata_rt");

        using (var lua1 = new LuaState())
        {
            var store1 = new PlayerDataStore();
            store1.BindLua(lua1);

            var persistence1 = new WorldPersistenceService(dataDir, "rpg_world");
            persistence1.BindRuntime(null, null, null, null, null, null, lua1, null, null, store1);
            persistence1.BindLua(lua1);

            var res = lua1.Global.DoString("""
                local events = 0
                local unsub = PlayerData.OnChanged(function(actor, section, cur, prev)
                    events = events + 1
                end)

                PlayerData.Set("player:Player01", "stats", { hp = 100, stamina = 80, level = 3 })
                PlayerData.Patch("player:Player01", "stats", { hp = 85, mana = 50 })
                PlayerData.Set("player:Player01", "equipment", { mainhand = "plasma_wrench", armor = "lunar_suit" })
                PlayerData.Set("npc:Merchant01", "inventory", { { id = "copper", count = 12 }, { id = "lamp", count = 4 } })

                unsub()
                -- Change after unsub does not increment events
                PlayerData.Patch("player:Player01", "stats", { xp = 250 })

                local stats = PlayerData.Get("player:Player01", "stats")
                local actors = PlayerData.ListActors()
                local sections = PlayerData.ListSections("player:Player01")
                local okSave = Save.SaveWorld()

                return events, stats.hp, stats.stamina, stats.mana, stats.xp, #actors, #sections, okSave
            """);

            Assert.AreEqual(4.0, res.Tuple[0].Number, "OnChanged should fire once per mutation prior to unsubscribe.");
            Assert.AreEqual(85.0, res.Tuple[1].Number);
            Assert.AreEqual(80.0, res.Tuple[2].Number);
            Assert.AreEqual(50.0, res.Tuple[3].Number);
            Assert.AreEqual(250.0, res.Tuple[4].Number);
            Assert.AreEqual(2.0, res.Tuple[5].Number);
            Assert.AreEqual(2.0, res.Tuple[6].Number);
            Assert.IsTrue(res.Tuple[7].Boolean);
        }

        // Fresh session restores both actors and all nested sections losslessly
        using (var lua2 = new LuaState())
        {
            var store2 = new PlayerDataStore();
            store2.BindLua(lua2);

            var persistence2 = new WorldPersistenceService(dataDir, "rpg_world");
            persistence2.BindRuntime(null, null, null, null, null, null, lua2, null, null, store2);
            persistence2.BindLua(lua2);

            Assert.IsTrue(persistence2.LoadWorld("rpg_world", out var err, reloadChunks: false), err);

            var res2 = lua2.Global.DoString("""
                local stats = PlayerData.Get("player:Player01", "stats")
                local equip = PlayerData.Get("player:Player01", "equipment")
                local npcInv = PlayerData.Get("npc:Merchant01", "inventory")
                local deleted = PlayerData.Delete("npc:Merchant01")
                local stillHasNpc = PlayerData.Has("npc:Merchant01")
                Save.SaveWorld()
                return stats.hp, stats.mana, stats.xp, equip.mainhand, npcInv[1].id, npcInv[1].count, deleted, stillHasNpc
            """);

            Assert.AreEqual(85.0, res2.Tuple[0].Number);
            Assert.AreEqual(50.0, res2.Tuple[1].Number);
            Assert.AreEqual(250.0, res2.Tuple[2].Number);
            Assert.AreEqual("plasma_wrench", res2.Tuple[3].String);
            Assert.AreEqual("copper", res2.Tuple[4].String);
            Assert.AreEqual(12.0, res2.Tuple[5].Number);
            Assert.IsTrue(res2.Tuple[6].Boolean);
            Assert.IsFalse(res2.Tuple[7].Boolean);

            // Stale deleted actor file should be pruned on save
            var playerFiles = Directory.GetFiles(persistence2.GetPlayersDirectory(), "*.json");
            Assert.HasCount(1, playerFiles, "Deleted actor's PlayerData file should be pruned on SaveWorld.");
        }
    }

    [TestMethod]
    public void BuildPreviewRenderer_SupportsSetBoxSetGridCellWithRotatedGridAndClear()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        var entities = new EntityManager(content, new AccessManager(), null, lua);
        var preview = new BuildPreviewRenderer(entities);

        entities.BindLua(lua);
        preview.BindLua(lua);

        // Spawn a 90-degree rotated, half-scale buildable grid at (10, 2, 5)
        var grid = entities.SpawnBuildableGrid("stone", new Vector3(10f, 2f, 5f), yawDeg: 90f, voxelScale: 0.5f);
        var anchor = grid.VoxelGrid!.AnchorCell;

        var res = lua.Global.DoString($$"""
            local vis0 = World.Preview.IsVisible()
            World.Preview.SetBox({ x = 1, y = 2, z = 3, sx = 2, sy = 1, sz = 0.5, yaw = 90, valid = false, label = "Door" })
            local stBox = World.Preview.GetState()

            local okCell = World.Preview.SetGridCell("{{grid.EntityId}}", {{anchor.X}}, {{anchor.Y}}, {{anchor.Z}}, { valid = true, label = "Grid Block" })
            local stCell = World.Preview.GetState()

            World.Preview.Clear()
            local visAfterClear = World.Preview.IsVisible()

            return vis0, stBox.valid, stBox.sx, stBox.yaw, stBox.label, okCell, stCell.sx, stCell.yaw, stCell.y, visAfterClear
        """);

        Assert.IsFalse(res.Tuple[0].Boolean);
        Assert.IsFalse(res.Tuple[1].Boolean);
        Assert.AreEqual(2.0, res.Tuple[2].Number, 1e-5);
        Assert.AreEqual(90.0, res.Tuple[3].Number, 1e-5);
        Assert.AreEqual("Door", res.Tuple[4].String);
        Assert.IsTrue(res.Tuple[5].Boolean);
        Assert.AreEqual(0.5, res.Tuple[6].Number, 1e-5, "Grid cell preview must inherit grid VoxelScale.");
        Assert.AreEqual(90.0, res.Tuple[7].Number, 1e-5, "Grid cell preview must inherit grid yaw.");
        Assert.AreEqual(2.25, res.Tuple[8].Number, 1e-4, "Cell center Y should be grid base Y (2.0) + half voxelScale (0.25).");
        Assert.IsFalse(res.Tuple[9].Boolean);
    }

    [TestMethod]
    public void PlayerDataSave_CanonicalizesActorFilenameToLowercaseAndPrunesLegacyCaseVariants()
    {
        string dataDir = CreateTempDir("playerdata_case");

        using var lua = new LuaState();
        var store = new PlayerDataStore();
        store.BindLua(lua);

        var persistence = new WorldPersistenceService(dataDir, "case_world");
        persistence.BindRuntime(null, null, null, null, null, null, lua, null, null, store);
        persistence.BindLua(lua);

        lua.Global.DoString("""
            PlayerData.Set("player:Alice", "stats", { hp = 100 })
            Save.SaveWorld()
        """);

        string playersDir = persistence.GetPlayersDirectory();
        var files1 = Directory.GetFiles(playersDir, "*.json");
        Assert.HasCount(1, files1);
        string fileName1 = Path.GetFileName(files1[0]);
        Assert.AreEqual(fileName1.ToLowerInvariant(), fileName1, "PlayerData filename must be canonical lowercase.");

        // Delete and recreate actor with different casing; canonical filename must stay identical and never leave duplicates.
        lua.Global.DoString("""
            PlayerData.Delete("player:Alice")
            PlayerData.Set("player:alice", "stats", { hp = 42 })
            Save.SaveWorld()
        """);

        var files2 = Directory.GetFiles(playersDir, "*.json");
        Assert.HasCount(1, files2);
        Assert.AreEqual(fileName1, Path.GetFileName(files2[0]), "Case-variant actor IDs must map to the exact same canonical filename.");

        // Verify reload restores latest value cleanly
        var store2 = new PlayerDataStore();
        using var lua2 = new LuaState();
        store2.BindLua(lua2);
        var persistence2 = new WorldPersistenceService(dataDir, "case_world");
        persistence2.BindRuntime(null, null, null, null, null, null, lua2, null, null, store2);
        Assert.IsTrue(persistence2.LoadWorld("case_world", out var err, reloadChunks: false), err);

        var hp = lua2.Global.DoString("""return PlayerData.Get("player:Alice", "stats").hp""").Number;
        Assert.AreEqual(42.0, hp);
    }

    [TestMethod]
    public void BuildPreviewRenderer_SetGridCell_MatchesVoxelGridScaleThenRotateOrder()
    {
        using var lua = new LuaState();
        var content = new WorldContentRegistry();
        var entities = new EntityManager(content, new AccessManager(), null, lua);
        var preview = new BuildPreviewRenderer(entities);

        // Spawn a buildable grid at origin rotated +90 deg around Y with nonuniform scale (2, 1, 1)
        var grid = entities.SpawnBuildableGrid("stone", Vector3.Zero, yawDeg: 90f, voxelScale: 1f);
        grid.Scale = new Vector3(2f, 1f, 1f);
        grid.RecalculateWorldBounds();
        var anchor = grid.VoxelGrid!.AnchorCell;

        // Pick an off-center cell (+2 in local X, +1 in local Z from anchor)
        int cx = anchor.X + 2;
        int cy = anchor.Y;
        int cz = anchor.Z + 1;

        Assert.IsTrue(preview.SetGridCell(grid.EntityId, cx, cy, cz));

        // Expected center via VoxelGridComponent.Draw3D's exact SRT chain (model offset -> scale -> yaw -> position)
        float rad = 90f * (MathF.PI / 180f);
        var expectedSrt = Matrix4x4.CreateTranslation(grid.VoxelGrid.ModelOriginOffset)
                        * Matrix4x4.CreateScale(grid.Scale * grid.VoxelGrid.VoxelScale)
                        * Matrix4x4.CreateRotationY(rad)
                        * Matrix4x4.CreateTranslation(grid.Position);
        var expectedCenter = Vector3.Transform(new Vector3(cx + 0.5f, cy + 0.5f, cz + 0.5f), expectedSrt);

        // Anchor local X=0, so +2 local X scaled by 2 => +4, +1 local Z scaled by 1 => +1;
        // rotated +90 deg around Y: (x*cos + z*sin, y, -x*sin + z*cos) => (1, 0.5, -4)
        Assert.AreEqual(1.0f, expectedCenter.X, 1e-4f);
        Assert.AreEqual(0.5f, expectedCenter.Y, 1e-4f);
        Assert.AreEqual(-4.0f, expectedCenter.Z, 1e-4f);

        Assert.AreEqual(expectedCenter.X, preview.State.Center.X, 1e-4f);
        Assert.AreEqual(expectedCenter.Y, preview.State.Center.Y, 1e-4f);
        Assert.AreEqual(expectedCenter.Z, preview.State.Center.Z, 1e-4f);
        Assert.AreEqual(2.0f, preview.State.Size.X, 1e-4f);
        Assert.AreEqual(1.0f, preview.State.Size.Y, 1e-4f);
        Assert.AreEqual(1.0f, preview.State.Size.Z, 1e-4f);
    }
}
