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
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;

namespace LunarRay.Core.Entities;

public readonly record struct SolidColliderBox(Vector3 Min, Vector3 Max);

public readonly record struct EntityRaycastHit(
    EntityNode Entity,
    Vector3 HitPoint,
    Vector3 Normal,
    float Distance);

public readonly record struct WorldRaycastResult(
    bool IsEntity,
    float Distance,
    Vector3 HitPoint,
    Vector3 Normal,
    EntityNode? Entity,
    OctreeRaycastHit? TerrainHit);

/// <summary>
/// Manages live EntityNode instances under World/Objects with a spatial hash grid,
/// flyweight prefab script dispatch, AABB raycasting, solid collision queries, and Lua bindings.
/// </summary>
public sealed class EntityManager
{
    private const float SpatialCellSize = 8f;

    private readonly WorldContentRegistry _contentRegistry;
    private readonly AccessManager _accessManager;
    private readonly ObjectsNode? _objectsRoot;
    private readonly LuaState? _lua;

    private readonly Dictionary<string, EntityNode> _entities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EntityLuaHandle> _handles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<EntityNode> _updatingEntities = [];
    private readonly Dictionary<(int X, int Y, int Z), HashSet<EntityNode>> _spatialGrid = new();
    private readonly Dictionary<EntityNode, ((int X, int Y, int Z) Min, (int X, int Y, int Z) Max)> _entityCells = new();
    private readonly List<EntityNode> _tickScratch = [];

    private long _nextEntityNumber;

    public int Count => _entities.Count;
    public AccessManager Access => _accessManager;
    public WorldContentRegistry ContentRegistry => _contentRegistry;

    /// <summary>Fired after an entity is instantiated and added to the scene, right before flyweight on_spawn runs.</summary>
    public event Action<EntityNode, PrefabDefinition>? OnEntitySpawned;

    /// <summary>Fired before an entity is destroyed and removed from the scene.</summary>
    public event Action<EntityNode>? OnEntityDestroying;

    public EntityManager(
        WorldContentRegistry contentRegistry,
        AccessManager accessManager,
        ObjectsNode? objectsRoot = null,
        LuaState? lua = null)
    {
        _contentRegistry = contentRegistry ?? throw new ArgumentNullException(nameof(contentRegistry));
        _accessManager = accessManager ?? throw new ArgumentNullException(nameof(accessManager));
        _objectsRoot = objectsRoot;
        _lua = lua;
    }

    public EntityNode Spawn(
        string prefabId,
        Vector3 position,
        float yawDeg = 0f,
        string? ownerId = null,
        string? customName = null,
        string? customId = null,
        string? accessGroup = null)
    {
        if (string.IsNullOrWhiteSpace(prefabId))
            throw new ArgumentException("Prefab ID is required.", nameof(prefabId));

        string trimmedPrefab = prefabId.Trim();
        if (!_contentRegistry.TryGetPrefab(trimmedPrefab, out var prefab))
            throw new KeyNotFoundException($"Prefab '{trimmedPrefab}' is not registered in WorldContentRegistry.");

        string entityId;
        if (!string.IsNullOrWhiteSpace(customId))
        {
            entityId = customId.Trim();
            if (_entities.ContainsKey(entityId))
                throw new InvalidOperationException($"Entity ID '{entityId}' already exists.");
        }
        else
        {
            do
            {
                entityId = $"ent_{++_nextEntityNumber:D6}";
            } while (_entities.ContainsKey(entityId));
        }

        string displayName = !string.IsNullOrWhiteSpace(customName)
            ? customName.Trim()
            : (!string.IsNullOrWhiteSpace(prefab.Name) ? prefab.Name : prefab.Id);

        var entity = new EntityNode(entityId, prefab.Id, displayName)
        {
            IsSolid = prefab.Solid,
            PrefabScript = prefab.CompiledScript,
            StateTable = _lua?.CreateTable(),
        };

        ApplyPrefabDefinition(entity, prefab);
        entity.SetTransform(position, yawDeg);

        if (!string.IsNullOrWhiteSpace(ownerId))
            entity.Access.OwnerId = ownerId.Trim();
        if (!string.IsNullOrWhiteSpace(accessGroup))
            entity.Access.AccessGroup = accessGroup.Trim();

        entity.OnBoundsChanged = UpdateSpatialHash;

        _entities[entityId] = entity;
        _handles[entityId] = new EntityLuaHandle(entity, this);
        UpdateSpatialHash(entity);
        _objectsRoot?.AddChild(entity);

        if (prefab.CompiledScript is not null && prefab.CompiledScript.HasEvent("on_update"))
            _updatingEntities.Add(entity);

        // Allow decoupled subsystems (IO ports, etc.) to hydrate before on_spawn executes.
        OnEntitySpawned?.Invoke(entity, prefab);

        DispatchEntityEvent(entity, "on_spawn");
        return entity;
    }

    public bool Destroy(string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId))
            return false;

        if (!_entities.TryGetValue(entityId.Trim(), out var entity))
            return false;

        OnEntityDestroying?.Invoke(entity);
        DispatchEntityEvent(entity, "on_destroy");

        entity.IsAlive = false;
        entity.OnBoundsChanged = null;

        _entities.Remove(entity.EntityId);
        _handles.Remove(entity.EntityId);
        _updatingEntities.Remove(entity);
        RemoveFromSpatialHash(entity);
        _objectsRoot?.RemoveChild(entity);
        entity.Unload();
        return true;
    }

    public void ClearAll()
    {
        var ids = _entities.Keys.ToArray();
        for (int i = 0; i < ids.Length; i++)
            Destroy(ids[i]);
    }

    public bool Contains(string entityId)
        => !string.IsNullOrWhiteSpace(entityId) && _entities.ContainsKey(entityId.Trim());

    public bool TryGet(string? entityId, out EntityNode entity)
    {
        if (!string.IsNullOrWhiteSpace(entityId) && _entities.TryGetValue(entityId.Trim(), out entity!))
            return true;
        entity = null!;
        return false;
    }

    public EntityNode? Get(string? entityId)
        => TryGet(entityId, out var entity) ? entity : null;

    public EntityLuaHandle GetHandle(EntityNode entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (_handles.TryGetValue(entity.EntityId, out var existing))
            return existing;
        var handle = new EntityLuaHandle(entity, this);
        if (entity.IsAlive && _entities.ContainsKey(entity.EntityId))
            _handles[entity.EntityId] = handle;
        return handle;
    }

    public IReadOnlyList<EntityNode> GetAll() => _entities.Values.ToArray();

    public IReadOnlyList<EntityNode> FindByPrefab(string prefabId)
    {
        if (string.IsNullOrWhiteSpace(prefabId))
            return [];
        string key = prefabId.Trim();
        return _entities.Values
            .Where(e => string.Equals(e.PrefabId, key, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public IReadOnlyList<EntityNode> FindByTag(string tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return [];
        return _entities.Values.Where(e => e.HasTag(tag)).ToArray();
    }

    public IReadOnlyList<EntityNode> QuerySphere(Vector3 center, float radius)
    {
        if (radius < 0f || _entities.Count == 0)
            return [];

        var rVec = new Vector3(radius);
        var minCell = ToCell(center - rVec);
        var maxCell = ToCell(center + rVec);
        float radiusSq = radius * radius;

        HashSet<EntityNode>? seen = null;
        List<EntityNode>? results = null;

        for (int cx = minCell.X; cx <= maxCell.X; cx++)
        {
            for (int cy = minCell.Y; cy <= maxCell.Y; cy++)
            {
                for (int cz = minCell.Z; cz <= maxCell.Z; cz++)
                {
                    if (!_spatialGrid.TryGetValue((cx, cy, cz), out var bucket))
                        continue;

                    foreach (var entity in bucket)
                    {
                        if (!entity.IsAlive)
                            continue;
                        seen ??= [];
                        if (!seen.Add(entity))
                            continue;

                        if (DistanceSqPointToAabb(center, entity.WorldBoundsMin, entity.WorldBoundsMax) <= radiusSq)
                        {
                            results ??= [];
                            results.Add(entity);
                        }
                    }
                }
            }
        }

        return results ?? (IReadOnlyList<EntityNode>)[];
    }

    public IReadOnlyList<EntityNode> QueryBox(Vector3 min, Vector3 max)
    {
        if (_entities.Count == 0)
            return [];

        var minCell = ToCell(min);
        var maxCell = ToCell(max);

        HashSet<EntityNode>? seen = null;
        List<EntityNode>? results = null;

        for (int cx = minCell.X; cx <= maxCell.X; cx++)
        {
            for (int cy = minCell.Y; cy <= maxCell.Y; cy++)
            {
                for (int cz = minCell.Z; cz <= maxCell.Z; cz++)
                {
                    if (!_spatialGrid.TryGetValue((cx, cy, cz), out var bucket))
                        continue;

                    foreach (var entity in bucket)
                    {
                        if (!entity.IsAlive)
                            continue;
                        seen ??= [];
                        if (!seen.Add(entity))
                            continue;

                        if (AabbOverlaps(min, max, entity.WorldBoundsMin, entity.WorldBoundsMax))
                        {
                            results ??= [];
                            results.Add(entity);
                        }
                    }
                }
            }
        }

        return results ?? (IReadOnlyList<EntityNode>)[];
    }

    /// <summary>
    /// Populates solid entity AABBs intersecting the given world-space query box for OctreeCollider.
    /// </summary>
    public void CollectSolidBoxesInAabb(Vector3 min, Vector3 max, List<SolidColliderBox> destination)
    {
        destination.Clear();
        if (_entities.Count == 0)
            return;

        var minCell = ToCell(min);
        var maxCell = ToCell(max);
        HashSet<EntityNode>? seen = null;

        for (int cx = minCell.X; cx <= maxCell.X; cx++)
        {
            for (int cy = minCell.Y; cy <= maxCell.Y; cy++)
            {
                for (int cz = minCell.Z; cz <= maxCell.Z; cz++)
                {
                    if (!_spatialGrid.TryGetValue((cx, cy, cz), out var bucket))
                        continue;

                    foreach (var entity in bucket)
                    {
                        if (!entity.IsAlive || !entity.IsSolid)
                            continue;
                        seen ??= [];
                        if (!seen.Add(entity))
                            continue;

                        if (AabbOverlaps(min, max, entity.WorldBoundsMin, entity.WorldBoundsMax))
                            destination.Add(new SolidColliderBox(entity.WorldBoundsMin, entity.WorldBoundsMax));
                    }
                }
            }
        }
    }

    public bool TryRaycast(
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out EntityRaycastHit hit,
        Func<EntityNode, bool>? filter = null)
    {
        hit = default;
        if (_entities.Count == 0 || maxDistance <= 0f)
            return false;

        float lenSq = direction.LengthSquared();
        if (lenSq < 1e-10f)
            return false;

        var dir = Vector3.Normalize(direction);
        var end = origin + (dir * maxDistance);
        var rayMin = Vector3.Min(origin, end);
        var rayMax = Vector3.Max(origin, end);

        float bestDist = maxDistance;
        bool found = false;
        EntityRaycastHit bestHit = default;

        void TestEntity(EntityNode entity)
        {
            if (!entity.IsAlive)
                return;
            if (filter is not null && !filter(entity))
                return;

            if (IntersectRayAabb(origin, dir, entity.WorldBoundsMin, entity.WorldBoundsMax, bestDist, out float tEnter, out var normal))
            {
                if (tEnter >= 0f && tEnter < bestDist)
                {
                    bestDist = tEnter;
                    found = true;
                    bestHit = new EntityRaycastHit(entity, origin + (dir * tEnter), normal, tEnter);
                }
            }
        }

        if (_entities.Count <= 64)
        {
            foreach (var entity in _entities.Values)
                TestEntity(entity);
        }
        else
        {
            var minCell = ToCell(rayMin);
            var maxCell = ToCell(rayMax);
            HashSet<EntityNode>? seen = null;

            for (int cx = minCell.X; cx <= maxCell.X; cx++)
            {
                for (int cy = minCell.Y; cy <= maxCell.Y; cy++)
                {
                    for (int cz = minCell.Z; cz <= maxCell.Z; cz++)
                    {
                        if (!_spatialGrid.TryGetValue((cx, cy, cz), out var bucket))
                            continue;

                        foreach (var entity in bucket)
                        {
                            seen ??= [];
                            if (seen.Add(entity))
                                TestEntity(entity);
                        }
                    }
                }
            }
        }

        hit = bestHit;
        return found;
    }

    /// <summary>
    /// Unified world raycast testing both octree terrain and entities, returning whichever hit is closer.
    /// </summary>
    public bool TryRaycastWorld(
        OctreeChunkStreamer? streamer,
        Vector3 origin,
        Vector3 direction,
        float maxDistance,
        out WorldRaycastResult result,
        bool includeTerrain = true,
        bool includeEntities = true,
        Func<EntityNode, bool>? entityFilter = null)
    {
        result = default;
        if (maxDistance <= 0f || direction.LengthSquared() < 1e-10f)
            return false;

        var dir = Vector3.Normalize(direction);
        OctreeRaycastHit terrainHit = default;
        EntityRaycastHit entityHit = default;
        bool hasTerrain = includeTerrain && streamer is not null && streamer.TryRaycast(origin, dir, maxDistance, out terrainHit);
        float entityMaxDist = hasTerrain ? terrainHit.Distance : maxDistance;
        bool hasEntity = includeEntities && TryRaycast(origin, dir, entityMaxDist, out entityHit, entityFilter);

        if (hasEntity && (!hasTerrain || entityHit.Distance <= terrainHit.Distance))
        {
            result = new WorldRaycastResult(
                IsEntity: true,
                Distance: entityHit.Distance,
                HitPoint: entityHit.HitPoint,
                Normal: entityHit.Normal,
                Entity: entityHit.Entity,
                TerrainHit: null);
            return true;
        }

        if (hasTerrain)
        {
            result = new WorldRaycastResult(
                IsEntity: false,
                Distance: terrainHit.Distance,
                HitPoint: terrainHit.HitPoint,
                Normal: OctreeRaycaster.GetFaceNormal(terrainHit.Face),
                Entity: null,
                TerrainHit: terrainHit);
            return true;
        }

        return false;
    }

    public bool Interact(string entityId, string actorId, out string? denyReason)
    {
        denyReason = null;
        if (!TryGet(entityId, out var entity) || !entity.IsAlive)
        {
            denyReason = "Entity not found.";
            return false;
        }

        if (!_accessManager.Can(actorId, entity, ActorPermission.Operate))
        {
            denyReason = "Permission denied (operate).";
            return false;
        }

        DispatchEntityEvent(entity, "on_interact", actorId: actorId);
        return true;
    }

    public void Tick(float dt)
    {
        if (dt <= 0f || _updatingEntities.Count == 0)
            return;

        _tickScratch.Clear();
        _tickScratch.AddRange(_updatingEntities);

        for (int i = 0; i < _tickScratch.Count; i++)
        {
            var entity = _tickScratch[i];
            if (!entity.IsAlive)
                continue;
            DispatchEntityEvent(entity, "on_update", dt: dt);
        }

        _tickScratch.Clear();
    }

    public bool DispatchEntityEvent(EntityNode entity, string eventName, string? actorId = null, float dt = 0f)
    {
        if (entity is null || !entity.IsAlive || entity.PrefabScript is null)
            return false;

        if (!entity.PrefabScript.HasEvent(eventName))
            return false;

        var ctx = new EntityScriptContext(eventName, GetHandle(entity), entity.StateTable, actorId, dt);
        return entity.PrefabScript.TryInvoke(eventName, ctx);
    }

    public static Vector3 SnapToVoxelGrid(Vector3 hitPoint, Vector3 hitNormal)
    {
        var p = hitPoint + (hitNormal * 0.05f);
        return new Vector3(
            MathF.Floor(p.X) + 0.5f,
            MathF.Floor(p.Y),
            MathF.Floor(p.Z) + 0.5f);
    }

    internal EntityNode? ResolveLuaEntity(DynValue entityOrId)
    {
        if (entityOrId is null || entityOrId.IsNil())
            return null;

        if (entityOrId.Type == DataType.String)
            return Get(entityOrId.String);

        if (entityOrId.Type == DataType.UserData && entityOrId.UserData?.Object is EntityLuaHandle handle)
            return handle.IsValid() ? handle.Node : null;

        return null;
    }

    public void BindLua(
        LuaState lua,
        OctreeChunkStreamer? streamer = null,
        Func<Camera3D>? cameraProvider = null)
    {
        ArgumentNullException.ThrowIfNull(lua);

        lua.RegisterType<EntityLuaHandle>();
        lua.RegisterType<EntityScriptContext>();

        lua.RegisterFunction("Entities.Spawn", new Func<string, double, double, double, DynValue?, EntityLuaHandle>((prefabId, x, y, z, opts) =>
        {
            float yaw = 0f;
            string? owner = null;
            string? name = null;
            string? customId = null;
            string? group = null;

            if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
            {
                var t = opts.Table;
                var yv = t.Get("yaw");
                if (yv.Type == DataType.Number) yaw = (float)yv.Number;
                var ov = t.Get("owner");
                if (ov.Type == DataType.String) owner = ov.String;
                var nv = t.Get("name");
                if (nv.Type == DataType.String) name = nv.String;
                var iv = t.Get("id");
                if (iv.Type == DataType.String) customId = iv.String;
                var gv = t.Get("group");
                if (gv.Type == DataType.String) group = gv.String;
            }

            try
            {
                var entity = Spawn(prefabId, new Vector3((float)x, (float)y, (float)z), yaw, owner, name, customId, group);
                return GetHandle(entity);
            }
            catch (Exception ex)
            {
                throw new ScriptRuntimeException(ex.Message);
            }
        }));

        lua.RegisterFunction("Entities.Destroy", new Func<DynValue, bool>(entityOrId =>
        {
            var entity = ResolveLuaEntity(entityOrId);
            return entity is not null && Destroy(entity.EntityId);
        }));

        lua.RegisterFunction("Entities.Get", new Func<string, EntityLuaHandle?>(entityId =>
            TryGet(entityId, out var entity) ? GetHandle(entity) : null));

        lua.RegisterFunction("Entities.Count", new Func<int>(() => Count));

        lua.RegisterFunction("Entities.GetAll", new Func<DynValue>(() => ToHandleList(lua, GetAll())));

        lua.RegisterFunction("Entities.QueryRadius", new Func<double, double, double, double, DynValue>((x, y, z, radius) =>
            ToHandleList(lua, QuerySphere(new Vector3((float)x, (float)y, (float)z), (float)radius))));

        lua.RegisterFunction("Entities.FindByPrefab", new Func<string, DynValue>(prefabId =>
            ToHandleList(lua, FindByPrefab(prefabId))));

        lua.RegisterFunction("Entities.FindByTag", new Func<string, DynValue>(tag =>
            ToHandleList(lua, FindByTag(tag))));

        lua.RegisterFunction("Entities.Interact", new Func<DynValue, string?, DynValue>((entityOrId, actorId) =>
        {
            var entity = ResolveLuaEntity(entityOrId);
            if (entity is null)
                return DynValue.NewTuple(DynValue.False, DynValue.NewString("Entity not found."));

            string resolvedActor = string.IsNullOrWhiteSpace(actorId) ? "player:Player01" : actorId.Trim();
            bool ok = Interact(entity.EntityId, resolvedActor, out var reason);
            return ok
                ? DynValue.NewTuple(DynValue.True, DynValue.Nil)
                : DynValue.NewTuple(DynValue.False, DynValue.NewString(reason ?? "Interaction failed."));
        }));

        lua.RegisterFunction("Entities.SnapToGrid", new Func<double, double, double, double?, double?, double?, DynValue>((x, y, z, nx, ny, nz) =>
        {
            var snapped = SnapToVoxelGrid(
                new Vector3((float)x, (float)y, (float)z),
                new Vector3((float)(nx ?? 0.0), (float)(ny ?? 0.0), (float)(nz ?? 0.0)));
            return DynValue.NewTuple(
                DynValue.NewNumber(snapped.X),
                DynValue.NewNumber(snapped.Y),
                DynValue.NewNumber(snapped.Z));
        }));

        lua.RegisterFunction("Entities.GetPrefabIds", new Func<DynValue>(() =>
        {
            var tbl = lua.CreateTable();
            int idx = 1;
            foreach (var kv in _contentRegistry.Prefabs.OrderBy(static k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (kv.Value.IsEntityPrefab)
                    tbl[idx++] = kv.Key;
            }
            return DynValue.NewTable(tbl);
        }));

        DynValue BuildRaycastTable(WorldRaycastResult hit)
        {
            var tbl = lua.CreateTable();
            tbl["kind"] = hit.IsEntity ? "entity" : "terrain";
            tbl["distance"] = hit.Distance;
            tbl["hitX"] = hit.HitPoint.X;
            tbl["hitY"] = hit.HitPoint.Y;
            tbl["hitZ"] = hit.HitPoint.Z;
            tbl["normalX"] = hit.Normal.X;
            tbl["normalY"] = hit.Normal.Y;
            tbl["normalZ"] = hit.Normal.Z;
            if (hit.Entity is not null)
                tbl["entity"] = UserData.Create(GetHandle(hit.Entity));
            if (hit.TerrainHit.HasValue)
                tbl["face"] = hit.TerrainHit.Value.Face.ToString();
            return DynValue.NewTable(tbl);
        }

        static (bool includeTerrain, bool includeEntities) ParseRaycastOpts(DynValue? opts)
        {
            bool includeTerrain = true;
            bool includeEntities = true;
            if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
            {
                var it = opts.Table.Get("includeTerrain");
                if (!it.IsNil()) includeTerrain = it.CastToBool();
                var ie = opts.Table.Get("includeEntities");
                if (!ie.IsNil()) includeEntities = ie.CastToBool();
            }
            return (includeTerrain, includeEntities);
        }

        lua.RegisterFunction("World.Raycast", new Func<double, double, double, double, double, double, double?, DynValue?, DynValue>((ox, oy, oz, dx, dy, dz, maxDist, opts) =>
        {
            var (includeTerrain, includeEntities) = ParseRaycastOpts(opts);
            float dist = (float)(maxDist ?? 64.0);
            if (!TryRaycastWorld(
                    streamer,
                    new Vector3((float)ox, (float)oy, (float)oz),
                    new Vector3((float)dx, (float)dy, (float)dz),
                    dist,
                    out var hit,
                    includeTerrain,
                    includeEntities))
            {
                return DynValue.Nil;
            }
            return BuildRaycastTable(hit);
        }));

        lua.RegisterFunction("World.RaycastFromCamera", new Func<double?, DynValue?, DynValue>((maxDist, opts) =>
        {
            if (cameraProvider is null)
                return DynValue.Nil;

            var cam = cameraProvider();
            var dir = cam.Target - cam.Position;
            if (dir.LengthSquared() < 1e-10f)
                return DynValue.Nil;

            var (includeTerrain, includeEntities) = ParseRaycastOpts(opts);
            float dist = (float)(maxDist ?? 64.0);
            if (!TryRaycastWorld(streamer, cam.Position, dir, dist, out var hit, includeTerrain, includeEntities))
                return DynValue.Nil;

            return BuildRaycastTable(hit);
        }));
    }

    private DynValue ToHandleList(LuaState lua, IReadOnlyList<EntityNode> nodes)
    {
        var tbl = lua.CreateTable();
        for (int i = 0; i < nodes.Count; i++)
            tbl[i + 1] = UserData.Create(GetHandle(nodes[i]));
        return DynValue.NewTable(tbl);
    }

    private static void ApplyPrefabDefinition(EntityNode entity, PrefabDefinition prefab)
    {
        if (prefab.Tags is { Count: > 0 })
        {
            foreach (var tag in prefab.Tags)
                entity.AddTag(tag);
        }

        if (prefab.Voxels is { Count: > 0 })
            entity.VoxelVisuals = prefab.Voxels;

        if (prefab.Visual is not null)
        {
            entity.VisualShape = string.IsNullOrWhiteSpace(prefab.Visual.Shape) ? "box" : prefab.Visual.Shape.Trim();
            entity.IsEmissive = prefab.Visual.Emissive;
            entity.DrawWireframeBorder = prefab.Visual.WireframeBorder;

            if (prefab.Visual.Color is { Length: >= 3 } c)
            {
                entity.Color = new Color(
                    Math.Clamp(c[0], 0, 255),
                    Math.Clamp(c[1], 0, 255),
                    Math.Clamp(c[2], 0, 255),
                    c.Length >= 4 ? Math.Clamp(c[3], 0, 255) : 255);
            }
        }
        else if (prefab.Voxels is { Count: > 0 })
        {
            entity.VisualShape = "voxels";
        }

        if (prefab.Bounds is not null)
        {
            var size = prefab.Bounds.Size is { Length: >= 3 } s
                ? new Vector3(s[0], s[1], s[2])
                : Vector3.One;
            var offset = prefab.Bounds.Offset is { Length: >= 3 } o
                ? new Vector3(o[0], o[1], o[2])
                : new Vector3(0f, size.Y * 0.5f, 0f);
            entity.SetLocalBounds(size, offset);
        }
        else if (prefab.Voxels is { Count: > 0 })
        {
            int minX = int.MaxValue, minY = int.MaxValue, minZ = int.MaxValue;
            int maxX = int.MinValue, maxY = int.MinValue, maxZ = int.MinValue;
            foreach (var v in prefab.Voxels)
            {
                if (v.X < minX) minX = v.X;
                if (v.Y < minY) minY = v.Y;
                if (v.Z < minZ) minZ = v.Z;
                if (v.X + 1 > maxX) maxX = v.X + 1;
                if (v.Y + 1 > maxY) maxY = v.Y + 1;
                if (v.Z + 1 > maxZ) maxZ = v.Z + 1;
            }
            var size = new Vector3(maxX - minX, maxY - minY, maxZ - minZ);
            var offset = new Vector3((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, (minZ + maxZ) * 0.5f);
            entity.SetLocalBounds(size, offset);
        }
        else
        {
            entity.SetLocalBounds(Vector3.One, new Vector3(0f, 0.5f, 0f));
        }
    }

    private void UpdateSpatialHash(EntityNode entity)
    {
        var newMin = ToCell(entity.WorldBoundsMin);
        var newMax = ToCell(entity.WorldBoundsMax);

        if (_entityCells.TryGetValue(entity, out var oldRange))
        {
            if (oldRange.Min == newMin && oldRange.Max == newMax)
                return;
            RemoveFromSpatialHash(entity);
        }

        for (int cx = newMin.X; cx <= newMax.X; cx++)
        {
            for (int cy = newMin.Y; cy <= newMax.Y; cy++)
            {
                for (int cz = newMin.Z; cz <= newMax.Z; cz++)
                {
                    var key = (cx, cy, cz);
                    if (!_spatialGrid.TryGetValue(key, out var bucket))
                    {
                        bucket = [];
                        _spatialGrid[key] = bucket;
                    }
                    bucket.Add(entity);
                }
            }
        }

        _entityCells[entity] = (newMin, newMax);
    }

    private void RemoveFromSpatialHash(EntityNode entity)
    {
        if (!_entityCells.TryGetValue(entity, out var range))
            return;

        for (int cx = range.Min.X; cx <= range.Max.X; cx++)
        {
            for (int cy = range.Min.Y; cy <= range.Max.Y; cy++)
            {
                for (int cz = range.Min.Z; cz <= range.Max.Z; cz++)
                {
                    var key = (cx, cy, cz);
                    if (_spatialGrid.TryGetValue(key, out var bucket))
                    {
                        bucket.Remove(entity);
                        if (bucket.Count == 0)
                            _spatialGrid.Remove(key);
                    }
                }
            }
        }

        _entityCells.Remove(entity);
    }

    private static (int X, int Y, int Z) ToCell(Vector3 worldPos) => (
        (int)MathF.Floor(worldPos.X / SpatialCellSize),
        (int)MathF.Floor(worldPos.Y / SpatialCellSize),
        (int)MathF.Floor(worldPos.Z / SpatialCellSize));

    private static bool AabbOverlaps(Vector3 aMin, Vector3 aMax, Vector3 bMin, Vector3 bMax)
        => aMin.X <= bMax.X && aMax.X >= bMin.X
        && aMin.Y <= bMax.Y && aMax.Y >= bMin.Y
        && aMin.Z <= bMax.Z && aMax.Z >= bMin.Z;

    private static float DistanceSqPointToAabb(Vector3 p, Vector3 min, Vector3 max)
    {
        float dx = p.X < min.X ? min.X - p.X : (p.X > max.X ? p.X - max.X : 0f);
        float dy = p.Y < min.Y ? min.Y - p.Y : (p.Y > max.Y ? p.Y - max.Y : 0f);
        float dz = p.Z < min.Z ? min.Z - p.Z : (p.Z > max.Z ? p.Z - max.Z : 0f);
        return (dx * dx) + (dy * dy) + (dz * dz);
    }

    private static bool IntersectRayAabb(
        Vector3 origin,
        Vector3 dir,
        Vector3 min,
        Vector3 max,
        float maxDist,
        out float tEnter,
        out Vector3 normal)
    {
        tEnter = 0f;
        normal = Vector3.UnitY;

        float tMin = 0f;
        float tMax = maxDist;
        var hitNormal = Vector3.Zero;

        // X slab
        if (!CheckSlab(origin.X, dir.X, min.X, max.X, Vector3.UnitX, ref tMin, ref tMax, ref hitNormal))
            return false;
        // Y slab
        if (!CheckSlab(origin.Y, dir.Y, min.Y, max.Y, Vector3.UnitY, ref tMin, ref tMax, ref hitNormal))
            return false;
        // Z slab
        if (!CheckSlab(origin.Z, dir.Z, min.Z, max.Z, Vector3.UnitZ, ref tMin, ref tMax, ref hitNormal))
            return false;

        tEnter = tMin;
        normal = hitNormal == Vector3.Zero ? -dir : hitNormal;
        return tMin <= tMax && tMin <= maxDist;
    }

    private static bool CheckSlab(
        float originAxis,
        float dirAxis,
        float minAxis,
        float maxAxis,
        Vector3 axisUnit,
        ref float tMin,
        ref float tMax,
        ref Vector3 hitNormal)
    {
        if (MathF.Abs(dirAxis) < 1e-8f)
            return originAxis >= minAxis && originAxis <= maxAxis;

        float inv = 1f / dirAxis;
        float t1 = (minAxis - originAxis) * inv;
        float t2 = (maxAxis - originAxis) * inv;
        var enterNormal = -axisUnit;

        if (t1 > t2)
        {
            (t1, t2) = (t2, t1);
            enterNormal = axisUnit;
        }

        if (t1 > tMin)
        {
            tMin = t1;
            hitNormal = enterNormal;
        }

        if (t2 < tMax)
            tMax = t2;

        return tMin <= tMax;
    }
}
