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
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.IO;
using LunarRay.Core.Persistence;
using LunarRay.Core.Sandbox;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;
using LunarRay.Lua;

namespace LunarRay.Tests;

[TestClass]
public sealed class GridBuilderAndHotbarTests
{
    private readonly List<string> _tempDirs = [];

    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestCleanup]
    public void Cleanup()
    {
        LuaFSBinder.ClearMountedVFS();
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

    private (LuaState Lua, EntityManager Entities, IONetworkManager Io, SandboxManager Sandboxes, PlayerDataStore PlayerData, BuildPreviewRenderer Preview, WorldPersistenceService Persistence) CreateRuntime(string dataDir)
    {
        string scriptsPath = TestPaths.FindScriptsPath();
        string assetsPath = Path.Combine(Directory.GetParent(scriptsPath)!.FullName, "Assets");
        LuaFSBinder.ClearMountedVFS();
        LuaFSBinder.MountVFS(new VirtualFileSystem("scripts", scriptsPath));
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assetsPath));

        var lua = new LuaState();
        var content = WorldContentRegistry.LoadFromAssetsVfs(lua);
        var access = new AccessManager();
        var entities = new EntityManager(content, access, null, lua);
        var io = new IONetworkManager(entities, access, lua);
        var sandboxes = new SandboxManager(entities, io);
        var playerData = new PlayerDataStore();
        var preview = new BuildPreviewRenderer(entities);
        var persistence = new WorldPersistenceService(dataDir, "build_test");

        entities.BindLua(lua);
        access.BindLua(lua, entities);
        io.BindLua(lua);
        sandboxes.BindLua(lua);
        playerData.BindLua(lua);
        preview.BindLua(lua);
        persistence.BindRuntime(null, entities, io, sandboxes, null, null, lua, null, null, playerData);
        persistence.BindLua(lua);
        lua.RegisterFunction("World.IsEditMode", new Func<bool>(() => false));

        return (lua, entities, io, sandboxes, playerData, preview, persistence);
    }

    [TestMethod]
    public void InventoryStatsHotbarAndEquippables_PersistAcrossWorldSaveAndReload()
    {
        string dataDir = CreateTempDir("inv_stats_persist");

        // Session 1: configure stats, inventory, hotbar, equip Lunar Exosuit -> verify derived stats -> save
        {
            var (lua, _, io, sandboxes, _, _, _) = CreateRuntime(dataDir);
            using (lua)
            using (io)
            using (sandboxes)
            {
                var res = lua.Global.DoString("""
                    local Catalog = require("Core.Build.Catalog")
                    local Inventory = require("Core.Inventory")
                    local Stats = require("Core.Stats")
                    local Hotbar = require("Core.Hotbar")

                    Catalog.Clear()
                    Catalog.RegisterDefaultPack()

                    local actor = "player:Player01"
                    Stats.EnsureDefaults(actor, { hp = 100, max_hp = 100, armor = 5 })
                    Inventory.Add(actor, "grid_stone", 24)
                    Inventory.Add(actor, "suit_lunar", 1)

                    local suit = Catalog.Get("suit_lunar")
                    Inventory.Equip(actor, suit.equipSlot, suit.id, Stats, suit.stats)

                    Hotbar.SetSlot(actor, 1, "grid_stone")
                    Hotbar.SetSlot(actor, 2, "switch")
                    Hotbar.Select(actor, 2)

                    local armorEquipped = Stats.Get(actor, "armor")
                    local maxHpEquipped = Stats.Get(actor, "max_hp")
                    local okSave = Save.SaveWorld()
                    return armorEquipped, maxHpEquipped, okSave
                """);

                Assert.AreEqual(25.0, res.Tuple[0].Number, "Base armor (5) + suit_lunar (+20) should equal 25.");
                Assert.AreEqual(125.0, res.Tuple[1].Number, "Base max_hp (100) + suit_lunar (+25) should equal 125.");
                Assert.IsTrue(res.Tuple[2].Boolean);
            }
        }

        // Session 2: fresh runtime loads world -> inventory, hotbar, equipment, and derived stats all match
        {
            var (lua, _, io, sandboxes, _, _, persistence) = CreateRuntime(dataDir);
            using (lua)
            using (io)
            using (sandboxes)
            {
                Assert.IsTrue(persistence.LoadWorld("build_test", out var err, reloadChunks: false), err);

                var res = lua.Global.DoString("""
                    local Inventory = require("Core.Inventory")
                    local Stats = require("Core.Stats")
                    local Hotbar = require("Core.Hotbar")
                    local actor = "player:Player01"

                    local stones = Inventory.Count(actor, "grid_stone")
                    local equippedArmorItem = Inventory.GetEquipped(actor, "armor")
                    local armorBefore = Stats.Get(actor, "armor")
                    local activeIdx = Hotbar.GetActiveIndex(actor)
                    local activeItem = Hotbar.GetActiveItemId(actor)

                    -- Unequip removes modifier cleanly
                    Inventory.Unequip(actor, "armor", Stats)
                    local armorAfterUnequip = Stats.Get(actor, "armor")

                    return stones, equippedArmorItem, armorBefore, activeIdx, activeItem, armorAfterUnequip
                """);

                Assert.AreEqual(24.0, res.Tuple[0].Number);
                Assert.AreEqual("suit_lunar", res.Tuple[1].String);
                Assert.AreEqual(25.0, res.Tuple[2].Number);
                Assert.AreEqual(2.0, res.Tuple[3].Number);
                Assert.AreEqual("switch", res.Tuple[4].String);
                Assert.AreEqual(5.0, res.Tuple[5].Number, "Unequipping armor should revert derived armor to base 5.");
            }
        }
    }

    [TestMethod]
    public void GridBuilder_PlacesRotatedGridExtendsVoxelsMountsDevicesEnforcesCostsAndAccess()
    {
        string dataDir = CreateTempDir("gridbuilder_flow");
        var (lua, entities, io, sandboxes, _, _, _) = CreateRuntime(dataDir);
        using (lua)
        using (io)
        using (sandboxes)
        {
            var res = lua.Global.DoString("""
                local Catalog = require("Core.Build.Catalog")
                local GridBuilder = require("Core.Build.GridBuilder")
                local Hotbar = require("Core.Hotbar")
                local Inventory = require("Core.Inventory")

                Catalog.Clear()
                Catalog.RegisterDefaultPack()
                -- Add a custom costed Lua placeable to test survival cost enforcement
                Catalog.Register({
                    id = "costed_pillar",
                    name = "Costed Pillar",
                    shortLabel = "PIL",
                    category = "Blocks",
                    kind = "grid_block",
                    brush = "stone",
                    cost = { grid_stone = 2 },
                })

                local actor = "player:Player01"
                GridBuilder.SetCreativeMode(true)
                GridBuilder.SetYaw(0)
                GridBuilder.Rotate(90)

                -- 1. Place a new buildable grid on terrain with 90-deg yaw
                Hotbar.SetSlot(actor, 1, "grid_stone")
                Hotbar.Select(actor, 1)
                local terrainHit = { kind = "terrain", hitX = 4.0, hitY = 0.0, hitZ = 4.0, normalX = 0, normalY = 1, normalZ = 0 }
                local prevVis = GridBuilder.UpdatePreview(actor, terrainHit)
                local okGrid, gridId = GridBuilder.PrimaryAction(actor, terrainHit)
                local grid = Entities.Get(gridId)
                local gridYaw = grid:GetYaw()
                local ax, ay, az = grid:GetAnchorCell()

                -- 2. Extend the grid on adjacent cell via face hit
                local gridFaceHit = {
                    kind = "entity", entity = grid,
                    hitX = 4.5, hitY = 0.5, hitZ = 4.0, normalX = 1, normalY = 0, normalZ = 0,
                    hitCellX = ax, hitCellY = ay, hitCellZ = az,
                    adjacentCellX = ax + 1, adjacentCellY = ay, adjacentCellZ = az,
                }
                local prevExtend = GridBuilder.UpdatePreview(actor, gridFaceHit)
                local okExtend = GridBuilder.PrimaryAction(actor, gridFaceHit)
                local voxelCountAfterExtend = grid:GetVoxelCount()

                -- 3. Mount a switch device directly onto the extended grid cell
                Hotbar.SetSlot(actor, 2, "switch")
                Hotbar.Select(actor, 2)
                local gridTopHit = {
                    kind = "entity", entity = grid,
                    hitX = 5.0, hitY = 1.0, hitZ = 4.0, normalX = 0, normalY = 1, normalZ = 0,
                    hitCellX = ax + 1, hitCellY = ay, hitCellZ = az,
                    adjacentCellX = ax + 1, adjacentCellY = ay + 1, adjacentCellZ = az,
                }
                local okMount, swId = GridBuilder.PrimaryAction(actor, gridTopHit)
                local sw = Entities.Get(swId)
                local mountedParent = sw:GetParentGridId()

                -- 4. Access check: stranger cannot remove voxel from player's grid
                local strangerDenied = not GridBuilder.SecondaryAction("player:Stranger", gridTopHit)

                -- 5. Survival mode cost check: fails without resources, succeeds after Inventory.Add
                GridBuilder.SetCreativeMode(false)
                Hotbar.SetSlot(actor, 3, "costed_pillar")
                Hotbar.Select(actor, 3)
                local failedWithoutCost = not GridBuilder.PrimaryAction(actor, terrainHit)
                Inventory.Add(actor, "grid_stone", 2)
                local okWithCost = GridBuilder.PrimaryAction(actor, terrainHit)
                local stonesRemaining = Inventory.Count(actor, "grid_stone")

                return prevVis, okGrid, gridYaw, prevExtend, okExtend, voxelCountAfterExtend, okMount, mountedParent == gridId, strangerDenied, failedWithoutCost, okWithCost, stonesRemaining
            """);

            Assert.IsTrue(res.Tuple[0].Boolean);
            Assert.IsTrue(res.Tuple[1].Boolean);
            Assert.AreEqual(90.0, res.Tuple[2].Number, 1e-4);
            Assert.IsTrue(res.Tuple[3].Boolean);
            Assert.IsTrue(res.Tuple[4].Boolean);
            Assert.AreEqual(2.0, res.Tuple[5].Number);
            Assert.IsTrue(res.Tuple[6].Boolean);
            Assert.IsTrue(res.Tuple[7].Boolean, "Switch placed on buildable grid should attach to parent grid.");
            Assert.IsTrue(res.Tuple[8].Boolean, "Stranger without configure permission must be denied deconstruction.");
            Assert.IsTrue(res.Tuple[9].Boolean, "Survival mode must reject placement when inventory lacks cost.");
            Assert.IsTrue(res.Tuple[10].Boolean, "Survival mode should place once required inventory items are present.");
            Assert.AreEqual(0.0, res.Tuple[11].Number, "Survival placement should consume the required cost.");
        }
    }

    [TestMethod]
    public void HotbarAndBuildCatalogUIs_AndBuildCommands_RenderAndOperateCleanly()
    {
        string dataDir = CreateTempDir("hotbar_ui_test");
        var (lua, _, io, sandboxes, _, _, _) = CreateRuntime(dataDir);
        using (lua)
        using (io)
        using (sandboxes)
        {
            var keyReg = new KeyBindingRegistry();
            keyReg.BindLua(lua);

            var res = lua.Global.DoString("""
                local UI = require("lib.LunarUI")
                local Build = require("Core.Build")
                Build.Shutdown()
                Build.Init()

                local draw = {
                    fill = function() end,
                    border = function() end,
                    text = function() end,
                    measure = function(s, sz) return #tostring(s or "") * ((sz or 14) * 0.6) end,
                    clip = function() end,
                    unclip = function() end,
                }
                local ctx = UI.Context({ renderer = draw })
                local vp = { x = 0, y = 0, width = 1280, height = 720 }

                -- Render Hotbar HUD frame
                ctx:Frame({ Build.HotbarUI._root }, vp, {})
                local hotbarVis = Build.HotbarUI._root.visible == true

                -- Open BuildCatalog on Library tab, render, switch to Character tab, render, close
                Build.BuildCatalogUI.Open("player:Player01")
                ctx:Frame({ Build.BuildCatalogUI._window }, vp, {})
                local libOpen = Build.BuildCatalogUI.IsOpen()

                Build.BuildCatalogUI._activeTab = "character"
                Build.BuildCatalogUI.Refresh()
                ctx:Frame({ Build.BuildCatalogUI._window }, vp, {})
                Build.BuildCatalogUI.Close()
                local closed = not Build.BuildCatalogUI.IsOpen()

                -- Load Commands folder and confirm give, catalog, buildmode registered cleanly
                Script.LoadScriptFolder("Commands")
                local CM = require("Core.Command.Manager")
                local hasCmds = CM.Find("catalog") ~= nil and CM.Find("give") ~= nil and CM.Find("buildmode") ~= nil

                Build.Shutdown()
                return hotbarVis, libOpen, closed, hasCmds
            """);

            Assert.IsTrue(res.Tuple[0].Boolean, "Hotbar HUD should initialize and render a frame cleanly.");
            Assert.IsTrue(res.Tuple[1].Boolean, "BuildCatalog window should open and render Library tab cleanly.");
            Assert.IsTrue(res.Tuple[2].Boolean, "BuildCatalog window should render Character tab and close cleanly.");
            Assert.IsTrue(res.Tuple[3].Boolean, "catalog, give, and buildmode console commands should register cleanly.");
        }
    }

    [TestMethod]
    public void GridBuilder_MountedPreview_EnforceConnectivity_NewGameRestore_AndSuppressedInventoryToggle()
    {
        string dataDir = CreateTempDir("gridbuilder_regressions");
        var (lua, entities, io, sandboxes, _, _, _) = CreateRuntime(dataDir);
        using (lua)
        using (io)
        using (sandboxes)
        {
            var tokenRegistry = new TokenRegistry();
            tokenRegistry.BindLua(lua);
            var keyReg = new KeyBindingRegistry();
            keyReg.BindLua(lua, tokenRegistry);

            var res = lua.Global.DoString("""
                local Build = require("Core.Build")
                local Catalog = require("Core.Build.Catalog")
                local GridBuilder = require("Core.Build.GridBuilder")
                local Hotbar = require("Core.Hotbar")
                local Stats = require("Core.Stats")
                local Inventory = require("Core.Inventory")

                Build.Shutdown()
                Build.Init()

                local actor = "player:Player01"

                -- 1. enforceConnectivity = false in catalog must propagate to SpawnBuildableGrid
                Catalog.Register({
                    id = "floating_block",
                    name = "Floating Block",
                    category = "Blocks",
                    kind = "grid_block",
                    brush = "stone",
                    connectivity = false,
                })
                Hotbar.SetSlot(actor, 1, "floating_block")
                Hotbar.Select(actor, 1)
                GridBuilder.SetYaw(90)
                local okFloat, floatId = GridBuilder.PrimaryAction(actor, {
                    kind = "terrain", hitX = 4, hitY = 2, hitZ = 4, normalX = 0, normalY = 1, normalZ = 0,
                })

                -- 2. Mounted device preview on rotated grid uses device entry.size and combined yaw (parent + builder)
                Catalog.Register({
                    id = "tall_panel",
                    name = "Tall Panel",
                    category = "Devices",
                    kind = "entity",
                    prefabId = "lamp",
                    size = { x = 0.4, y = 2.0, z = 0.8 },
                })
                Hotbar.SetSlot(actor, 2, "tall_panel")
                Hotbar.Select(actor, 2)
                GridBuilder.SetYaw(90) -- parent yaw is 90 => combined yaw must be 180

                local gridEnt = Entities.Get(floatId)
                local ax, ay, az = gridEnt:GetAnchorCell()
                local bx, by, bz = gridEnt:GetCellBaseWorldPosition(ax, ay + 1, az)
                local hitGrid = {
                    kind = "entity",
                    entity = gridEnt,
                    hitX = bx, hitY = by, hitZ = bz,
                    normalX = 0, normalY = 1, normalZ = 0,
                    hitCellX = ax, hitCellY = ay, hitCellZ = az,
                }
                GridBuilder.UpdatePreview(actor, hitGrid)
                local p1 = World.Preview.GetState()

                GridBuilder.Rotate(90) -- builder yaw 180 => combined yaw 270
                GridBuilder.UpdatePreview(actor, hitGrid)
                local p2 = World.Preview.GetState()

                -- 3. Save.NewGame() clears PlayerData and re-triggers Build defaults via Save.OnWorldLoaded
                local okNew = Save.NewGame("fresh_world")
                local slot1AfterNew = Hotbar.GetSlot(actor, 1)
                local hpAfterNew = Stats.Get(actor, "hp")
                local suitAfterNew = Inventory.Count(actor, "suit_lunar")

                -- 4. Opening BuildCatalog acquires Input.Suppress; toggle_inventory still closes it
                Build.BuildCatalogUI.Open(actor)
                local openBefore = Build.BuildCatalogUI.IsOpen()
                local suppressedWhileOpen = Input.Suppress.IsActive()

                return okFloat, floatId, p1.sx, p1.sy, p1.sz, p1.yaw, p1.y, by + 1.0, p2.yaw,
                       okNew, slot1AfterNew, hpAfterNew, suitAfterNew, openBefore, suppressedWhileOpen
            """);

            Assert.IsTrue(res.Tuple[0].Boolean);
            Assert.IsFalse(string.IsNullOrWhiteSpace(res.Tuple[1].String));
            Assert.AreEqual(0.4, res.Tuple[2].Number, 1e-4, "Mounted device preview must use entry.size.x.");
            Assert.AreEqual(2.0, res.Tuple[3].Number, 1e-4, "Mounted device preview must use entry.size.y.");
            Assert.AreEqual(0.8, res.Tuple[4].Number, 1e-4, "Mounted device preview must use entry.size.z.");
            Assert.AreEqual(180.0, res.Tuple[5].Number, 1e-4, "Mounted device preview yaw must combine parent yaw (90) + builder yaw (90).");
            Assert.AreEqual(res.Tuple[7].Number, res.Tuple[6].Number, 1e-4, "Mounted device preview Y center must sit at baseY + entry.size.y * 0.5.");
            Assert.AreEqual(270.0, res.Tuple[8].Number, 1e-4, "Pressing Q must rotate mounted device preview yaw live.");

            Assert.IsTrue(res.Tuple[9].Boolean, "Save.NewGame should succeed.");
            Assert.AreEqual("grid_stone", res.Tuple[10].String, "NewGame must restore default Build hotbar via Save.OnWorldLoaded.");
            Assert.AreEqual(100.0, res.Tuple[11].Number, "NewGame must restore default Build stats via Save.OnWorldLoaded.");
            Assert.AreEqual(1.0, res.Tuple[12].Number, "NewGame must restore starter gear via Save.OnWorldLoaded.");
            Assert.IsTrue(res.Tuple[13].Boolean, "BuildCatalog should be open.");
            Assert.IsTrue(res.Tuple[14].Boolean, "BuildCatalog should activate Input.Suppress.");

            // Trigger toggle_inventory just as Program.cs does while suppressed & not typing
            Assert.IsTrue(keyReg.TriggerActionPress("toggle_inventory"));
            var closedAfterToggle = lua.Global.DoString("""
                local Build = require("Core.Build")
                local isOpen = Build.BuildCatalogUI.IsOpen()
                local stillSuppressed = Input.Suppress.IsActive()
                -- Verify enforceConnectivity=false survived on a fresh grid without pruning
                local Catalog = require("Core.Build.Catalog")
                local GridBuilder = require("Core.Build.GridBuilder")
                local Hotbar = require("Core.Hotbar")
                Hotbar.SetSlot("player:Player01", 1, "floating_block")
                Hotbar.Select("player:Player01", 1)
                local _, fid = GridBuilder.PrimaryAction("player:Player01", {
                    kind = "terrain", hitX = 4, hitY = 2, hitZ = 4, normalX = 0, normalY = 1, normalZ = 0,
                })
                Build.Shutdown()
                return isOpen, stillSuppressed, fid
            """);

            Assert.IsFalse(closedAfterToggle.Tuple[0].Boolean, "toggle_inventory must close BuildCatalog while suppressed.");
            Assert.IsFalse(closedAfterToggle.Tuple[1].Boolean, "Closing BuildCatalog must release Input.Suppress.");
            string fid2 = closedAfterToggle.Tuple[2].String;
            Assert.IsTrue(entities.TryGet(fid2, out var floatGrid) && floatGrid.VoxelGrid is not null);
            Assert.IsFalse(floatGrid.VoxelGrid.EnforceConnectivity, "GridBuilder must forward enforceConnectivity=false to SpawnBuildableGrid.");
        }
    }

    [TestMethod]
    public void BuildInit_DoesNotReplenishRemovedStarterGearOrIntentionallyEmptiedHotbarOnLoad()
    {
        string dataDir = CreateTempDir("build_defaults_once");
        var (lua, _, io, sandboxes, _, _, _) = CreateRuntime(dataDir);
        using (lua)
        using (io)
        using (sandboxes)
        {
            var res = lua.Global.DoString("""
                local Build = require("Core.Build")
                local Hotbar = require("Core.Hotbar")
                local Inventory = require("Core.Inventory")

                Build.Shutdown()
                Build.Init()

                local actor = "player:Player01"
                local initSuit = Inventory.Count(actor, "suit_lunar")
                local initWrench = Inventory.Count(actor, "tool_plasma_wrench")

                -- Intentionally clear all hotbar slots and remove both starter items
                for i = 1, Hotbar.SLOT_COUNT do
                    Hotbar.ClearSlot(actor, i)
                end
                Inventory.Remove(actor, "suit_lunar", 1)
                Inventory.Remove(actor, "tool_plasma_wrench", 1)

                -- Save and reload the same world: neither hotbar nor starter gear should be replenished
                Save.SaveWorld()
                Save.LoadWorld()

                local anyHotbarAfterLoad = false
                for i = 1, Hotbar.SLOT_COUNT do
                    if Hotbar.GetSlot(actor, i) ~= nil then
                        anyHotbarAfterLoad = true
                    end
                end
                local suitAfterLoad = Inventory.Count(actor, "suit_lunar")
                local wrenchAfterLoad = Inventory.Count(actor, "tool_plasma_wrench")

                -- Starting a brand new game (no InitialData) SHOULD seed defaults again
                Save.NewGame("clean_start")
                local slot1AfterNew = Hotbar.GetSlot(actor, 1)
                local suitAfterNew = Inventory.Count(actor, "suit_lunar")
                local wrenchAfterNew = Inventory.Count(actor, "tool_plasma_wrench")

                Build.Shutdown()
                return initSuit, initWrench, anyHotbarAfterLoad, suitAfterLoad, wrenchAfterLoad,
                       slot1AfterNew, suitAfterNew, wrenchAfterNew
            """);

            Assert.AreEqual(1.0, res.Tuple[0].Number);
            Assert.AreEqual(1.0, res.Tuple[1].Number);
            Assert.IsFalse(res.Tuple[2].Boolean, "Intentionally emptied hotbar must stay empty across Save.LoadWorld().");
            Assert.AreEqual(0.0, res.Tuple[3].Number, "Removed starter armor must not be replenished on Save.LoadWorld().");
            Assert.AreEqual(0.0, res.Tuple[4].Number, "Removed starter wrench must not be replenished on Save.LoadWorld().");
            Assert.AreEqual("grid_stone", res.Tuple[5].String, "Save.NewGame() should seed default hotbar for a fresh world.");
            Assert.AreEqual(1.0, res.Tuple[6].Number, "Save.NewGame() should seed starter armor for a fresh world.");
            Assert.AreEqual(1.0, res.Tuple[7].Number, "Save.NewGame() should seed starter wrench for a fresh world.");
        }
    }
}
