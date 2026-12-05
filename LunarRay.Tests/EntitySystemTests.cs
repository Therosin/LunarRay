using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Access;
using LunarRay.Core.Entities;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Lua;
using Raylib_cs;

namespace LunarRay.Tests;

[TestClass]
public sealed class EntitySystemTests
{
    [TestInitialize]
    public void Setup() => LuaMainThread.MarkMainThread();

    [TestMethod]
    public void FlyweightPrefabScript_MaintainsIsolatedPerInstanceState_AndLifecycle()
    {
        using var lua = new LuaState();
        var registry = new WorldContentRegistry();
        var access = new AccessManager();
        var objects = new ObjectsNode();

        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "test_door",
            Name = "Test Door",
            Kind = "entity",
            Solid = true,
            Bounds = new PrefabBoundsSpec { Size = [1f, 2f, 0.3f], Offset = [0f, 1f, 0f] },
            Script = new ScriptSpec
            {
                Source = """
                    destroyed_count = 0
                    function on_spawn(ctx)
                        ctx.state.is_open = false
                        ctx.state.uses = 0
                    end
                    function on_interact(ctx)
                        ctx.state.is_open = not ctx.state.is_open
                        ctx.state.uses = ctx.state.uses + 1
                        ctx.state.last_actor = ctx.actor
                        ctx.entity:SetSolid(not ctx.state.is_open)
                    end
                    function on_destroy(ctx)
                        destroyed_count = destroyed_count + 1
                    end
                """,
                Events = new Dictionary<string, string>
                {
                    ["on_spawn"] = "on_spawn",
                    ["on_interact"] = "on_interact",
                    ["on_destroy"] = "on_destroy",
                },
            },
        }, lua);

        var manager = new EntityManager(registry, access, objects, lua);
        manager.BindLua(lua);
        access.BindLua(lua, manager);

        var doorA = manager.Spawn("test_door", new Vector3(0.5f, 0f, 0.5f), yawDeg: 0f);
        var doorB = manager.Spawn("test_door", new Vector3(10.5f, 0f, 0.5f), yawDeg: 90f);

        Assert.AreEqual(2, manager.Count);
        Assert.HasCount(2, objects.Children);
        Assert.IsTrue(doorA.IsSolid);
        Assert.IsTrue(doorB.IsSolid);

        // Interact only with doorA: doorA opens, doorB remains closed (isolated ctx.state!)
        Assert.IsTrue(manager.Interact(doorA.EntityId, "player:Player01", out var deny));
        Assert.IsNull(deny);
        Assert.IsFalse(doorA.IsSolid);
        Assert.IsTrue(doorB.IsSolid);

        Assert.IsTrue(doorA.StateTable!.Get("is_open").Boolean);
        Assert.IsFalse(doorB.StateTable!.Get("is_open").Boolean);
        Assert.AreEqual(1.0, doorA.StateTable.Get("uses").Number);
        Assert.AreEqual(0.0, doorB.StateTable.Get("uses").Number);
        Assert.AreEqual("player:Player01", doorA.StateTable.Get("last_actor").String);

        // Yaw 90 deg rotates 1.0 x 2.0 x 0.3 bounds cleanly to 0.3 x 2.0 x 1.0
        var sizeA = doorA.WorldBoundsMax - doorA.WorldBoundsMin;
        var sizeB = doorB.WorldBoundsMax - doorB.WorldBoundsMin;
        Assert.AreEqual(1.0f, sizeA.X, 0.01f);
        Assert.AreEqual(0.3f, sizeA.Z, 0.01f);
        Assert.AreEqual(0.3f, sizeB.X, 0.01f);
        Assert.AreEqual(1.0f, sizeB.Z, 0.01f);

        // Destroy fires on_destroy and detaches from scene tree
        bool destroyingHookCalled = false;
        manager.OnEntityDestroying += e => { if (e.EntityId == doorA.EntityId) destroyingHookCalled = true; };
        Assert.IsTrue(manager.Destroy(doorA.EntityId));
        Assert.IsTrue(destroyingHookCalled);
        Assert.AreEqual(1, manager.Count);
        Assert.HasCount(1, objects.Children);
    }

    [TestMethod]
    public void SpatialHash_UpdatesOnMove_AndRaycastHitsClosestEntity()
    {
        using var lua = new LuaState();
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "crate",
            Name = "Crate",
            Kind = "entity",
            Solid = true,
            Tags = ["storage"],
        }, lua);

        var access = new AccessManager();
        var manager = new EntityManager(registry, access, null, lua);
        manager.BindLua(lua, streamer: null, cameraProvider: () => new Camera3D
        {
            Position = new Vector3(0.5f, 0.5f, -5f),
            Target = new Vector3(0.5f, 0.5f, 5f),
            Up = Vector3.UnitY,
        });

        var nearCrate = manager.Spawn("crate", new Vector3(0.5f, 0f, 2.5f));
        var farCrate = manager.Spawn("crate", new Vector3(0.5f, 0f, 20.5f));

        Assert.HasCount(1, manager.QuerySphere(new Vector3(0.5f, 0.5f, 2.5f), 2f));
        Assert.HasCount(2, manager.FindByTag("storage"));

        // Move farCrate across spatial hash cells into range of origin
        farCrate.SetPosition(new Vector3(0.5f, 0f, 0.5f));
        Assert.HasCount(2, manager.QuerySphere(new Vector3(0.5f, 0.5f, 1.5f), 3f));

        // Raycast from z = -5 along +Z should hit farCrate (now at z=0.5, bounds [0..1]) before nearCrate (at z=2.5)
        Assert.IsTrue(manager.TryRaycast(new Vector3(0.5f, 0.5f, -5f), Vector3.UnitZ, 30f, out var hit));
        Assert.AreEqual(farCrate.EntityId, hit.Entity.EntityId);
        Assert.AreEqual(5.0f, hit.Distance, 0.01f);
        Assert.AreEqual(-1.0f, hit.Normal.Z, 0.01f);

        // Lua World.RaycastFromCamera returns matching entity hit
        var res = lua.Global.DoString("""
            local h = World.RaycastFromCamera(30)
            return h and h.kind or "nil", h and h.entity:GetId() or "none", h and h.distance or -1
        """);
        Assert.AreEqual("entity", res.Tuple[0].String);
        Assert.AreEqual(farCrate.EntityId, res.Tuple[1].String);
        Assert.AreEqual(5.0, res.Tuple[2].Number, 0.05);
    }

    [TestMethod]
    public void SolidEntityCollision_BlocksWhenClosed_PassesWhenOpen_AndSupportsStandingOnTop()
    {
        using var lua = new LuaState();
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "door",
            Name = "Door",
            Kind = "entity",
            Solid = true,
            Bounds = new PrefabBoundsSpec { Size = [1f, 2.2f, 0.4f], Offset = [0f, 1.1f, 0f] },
        }, lua);
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "platform",
            Name = "Platform",
            Kind = "entity",
            Solid = true,
            Bounds = new PrefabBoundsSpec { Size = [2f, 1f, 2f], Offset = [0f, 0.5f, 0f] },
        }, lua);

        var manager = new EntityManager(registry, new AccessManager(), null, lua);
        var door = manager.Spawn("door", new Vector3(0f, 0.05f, 2.0f));
        _ = manager.Spawn("platform", new Vector3(10f, 1.0f, 10f));

        // Walking into closed door at z=2.0 (minZ=1.8) should hit wall and stop
        var blocked = OctreeCollider.MoveAndSlide(
            streamer: null,
            feetPos: new Vector3(0f, 0.05f, 1.0f),
            velocity: new Vector3(0f, 0f, 6f),
            radius: 0.34f,
            height: 1.75f,
            stepHeight: 0.5f,
            wasGrounded: true,
            dt: 0.25f,
            entityManager: manager);
        Assert.IsTrue(blocked.HitWall, "Closed solid door should block horizontal movement.");
        Assert.IsLessThan(1.6f, blocked.Position.Z, "Player should remain in front of closed door.");

        // Opening door (IsSolid = false) allows walking straight through
        door.IsSolid = false;
        var passed = OctreeCollider.MoveAndSlide(
            streamer: null,
            feetPos: new Vector3(0f, 0.05f, 1.0f),
            velocity: new Vector3(0f, 0f, 6f),
            radius: 0.34f,
            height: 1.75f,
            stepHeight: 0.5f,
            wasGrounded: true,
            dt: 0.25f,
            entityManager: manager);
        Assert.IsFalse(passed.HitWall, "Open non-solid door should allow passage.");
        Assert.AreEqual(2.5f, passed.Position.Z, 0.05f);

        // Anti-trap: if door closes while player is inside it, player can still walk out
        door.IsSolid = true;
        var escaped = OctreeCollider.MoveAndSlide(
            streamer: null,
            feetPos: new Vector3(0f, 0.05f, 2.0f),
            velocity: new Vector3(0f, 0f, 6f),
            radius: 0.34f,
            height: 1.75f,
            stepHeight: 0.5f,
            wasGrounded: true,
            dt: 0.25f,
            entityManager: manager);
        Assert.IsGreaterThan(2.5f, escaped.Position.Z, "Player trapped inside a newly closed door must be able to exit.");

        // Landing on top of a solid platform entity (top at Y = 2.0) grounds the player
        var landed = OctreeCollider.MoveAndSlide(
            streamer: null,
            feetPos: new Vector3(10f, 2.15f, 10f),
            velocity: new Vector3(0f, -4f, 0f),
            radius: 0.34f,
            height: 1.75f,
            stepHeight: 0.5f,
            wasGrounded: false,
            dt: 0.1f,
            entityManager: manager);
        Assert.IsTrue(landed.IsGrounded);
        Assert.AreEqual(2.0f, landed.Position.Y, 0.02f);
    }

    [TestMethod]
    public void AccessManager_EnforcesOwnershipGrants_AndSupportsLuaPolicyWithGameKeys()
    {
        using var lua = new LuaState();
        var keys = new GameKeyRegistry();
        keys.BindLua(lua);

        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "vault",
            Name = "Vault",
            Kind = "entity",
            Solid = true,
        }, lua);

        var access = new AccessManager();
        var manager = new EntityManager(registry, access, null, lua);
        manager.BindLua(lua);
        access.BindLua(lua, manager);

        var res = lua.Global.DoString("""
            local vault = Entities.Spawn("vault", 0, 0, 0, { owner = "npc:NPC01", group = "castle_security" })
            local ownerCanAll = Access.Can("npc:NPC01", vault, "all")
            local playerBlocked = not Access.Can("player:Player01", vault, "operate")
            local systemAllowed = Access.Can("system", vault, "all")

            -- Grant operate only (still cannot inspect or configure)
            Access.Grant(vault, "player:Player01", "operate")
            local canOperate = Access.Can("player:Player01", vault, "operate")
            local cannotInspect = not Access.Can("player:Player01", vault, "inspect")

            -- Revoke operate again
            Access.Revoke(vault, "player:Player01", "operate")
            local revokedOk = not Access.Can("player:Player01", vault, "operate")

            -- Custom Lua policy backed by GameKeys!
            local passKey = GameKeys.Create("castle_pass", true)
            Access.SetPolicy(function(actor, entity, perm)
                if actor == "player:Player01" and entity:GetAccessGroup() == "castle_security" and perm == "inspect" then
                    return not passKey:IsConsumed() and passKey:GetValue() == true
                end
                return nil -- fall through to engine defaults
            end)

            local policyGrantedInspect = Access.Can("player:Player01", vault, "inspect")
            local policyFallbackOwner = Access.Can("npc:NPC01", vault, "configure")
            passKey:Consume()
            local policyRevokedAfterConsume = not Access.Can("player:Player01", vault, "inspect")

            return ownerCanAll, playerBlocked, systemAllowed, canOperate, cannotInspect, revokedOk,
                   policyGrantedInspect, policyFallbackOwner, policyRevokedAfterConsume
        """);

        for (int i = 0; i < 9; i++)
            Assert.IsTrue(res.Tuple[i].Boolean, $"Access assertion #{i + 1} failed.");
    }

    [TestMethod]
    public void StaleLuaHandle_AndOnUpdateDispatch_AndSnapToGrid_WorkCleanly()
    {
        using var lua = new LuaState();
        var registry = new WorldContentRegistry();
        registry.RegisterPrefab(new PrefabDefinition
        {
            Id = "ticker",
            Name = "Ticker",
            Kind = "entity",
            Script = new ScriptSpec
            {
                Source = """
                    function on_spawn(ctx) ctx.state.elapsed = 0 end
                    function on_update(ctx) ctx.state.elapsed = ctx.state.elapsed + ctx.dt end
                """,
                Events = new Dictionary<string, string>
                {
                    ["on_spawn"] = "on_spawn",
                    ["on_update"] = "on_update",
                },
            },
        }, lua);

        var manager = new EntityManager(registry, new AccessManager(), null, lua);
        manager.BindLua(lua);

        var ent = manager.Spawn("ticker", Vector3.Zero);
        manager.Tick(0.25f);
        manager.Tick(0.50f);
        Assert.AreEqual(0.75, ent.StateTable!.Get("elapsed").Number, 0.001);

        var luaCheck = lua.Global.DoString($"""
            local h = Entities.Get("{ent.EntityId}")
            local validBefore = h:IsValid()
            Entities.Destroy(h)
            local validAfter = h:IsValid()
            local ok, err = pcall(function() h:SetPosition(1, 2, 3) end)
            local sx, sy, sz = Entities.SnapToGrid(4.2, 3.0, -1.7, 0, 1, 0)
            return validBefore, validAfter, ok, err, sx, sy, sz
        """);

        Assert.IsTrue(luaCheck.Tuple[0].Boolean);
        Assert.IsFalse(luaCheck.Tuple[1].Boolean);
        Assert.IsFalse(luaCheck.Tuple[2].Boolean, "Mutating a destroyed entity handle should throw cleanly into pcall.");
        StringAssert.Contains(luaCheck.Tuple[3].String, "destroyed");
        Assert.AreEqual(4.5, luaCheck.Tuple[4].Number, 0.001);
        Assert.AreEqual(3.0, luaCheck.Tuple[5].Number, 0.001);
        Assert.AreEqual(-1.5, luaCheck.Tuple[6].Number, 0.001);
    }
}
