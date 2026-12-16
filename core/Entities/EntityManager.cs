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
using LunarRay.Assets;
using LunarRay.FileSystem;
using LunarRay.Core.Access;
using LunarRay.Core.AI;
using LunarRay.Core.Animation;
using LunarRay.Core.Materials;
using LunarRay.Core.Rendering;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.Entities;

public readonly record struct SolidColliderBox(Vector3 Min, Vector3 Max);

public readonly record struct EntityRaycastHit(
    EntityNode Entity,
    Vector3 HitPoint,
    Vector3 Normal,
    float Distance,
    VoxelGridCell? HitCell = null,
    VoxelGridCell? AdjacentCell = null);

public readonly record struct WorldRaycastResult(
    bool IsEntity,
    float Distance,
    Vector3 HitPoint,
    Vector3 Normal,
    EntityNode? Entity,
    OctreeRaycastHit? TerrainHit,
    VoxelGridCell? HitCell = null,
    VoxelGridCell? AdjacentCell = null);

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
    private BrushRegistry _brushes;
    private OctreeChunkStreamer? _renderStreamer;

    private readonly Dictionary<string, EntityNode> _entities = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, PrefabModel> _prefabModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<PrefabDefinition, VoxelGridComponent.SharedPrefabMesh> _inlinePrefabMeshes = new();
    private long _prefabBrushRevision = -1;
    private readonly Dictionary<string, EntityLuaHandle> _handles = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<EntityNode> _updatingEntities = [];
    private readonly HashSet<EntityNode> _dirtyConnectivityGrids = [];
    private readonly Dictionary<(int X, int Y, int Z), HashSet<EntityNode>> _spatialGrid = new();
    private readonly Dictionary<EntityNode, ((int X, int Y, int Z) Min, (int X, int Y, int Z) Max)> _entityCells = new();
    private readonly List<EntityNode> _tickScratch = [];

    private sealed record PrefabModel(VirtualFileSystem FileSystem, VfsFileInfo Info, VoxelModelData Data)
    {
        public Dictionary<int, VoxelGridComponent.SharedPrefabMesh> Meshes { get; } = [];
    }

    private long _nextEntityNumber;

    public int Count => _entities.Count;
    public AccessManager Access => _accessManager;
    public WorldContentRegistry ContentRegistry => _contentRegistry;
    public BrushRegistry Brushes => _brushes;
    public PointLightManager? PointLights { get; internal set; }
    public AiSimulationManager Ai { get; } = new();
    public AnimationScheduler Animations { get; } = new();

    /// <summary>Fired after an entity is instantiated and added to the scene, right before flyweight on_spawn runs. Prefab is null for ad-hoc grids/models.</summary>
    public event Action<EntityNode, PrefabDefinition?>? OnEntitySpawned;

    /// <summary>Fired before an entity is destroyed and removed from the scene.</summary>
    public event Action<EntityNode>? OnEntityDestroying;

    public EntityManager(
        WorldContentRegistry contentRegistry,
        AccessManager accessManager,
        ObjectsNode? objectsRoot = null,
        LuaState? lua = null,
        BrushRegistry? brushes = null,
        OctreeChunkStreamer? renderStreamer = null)
    {
        _contentRegistry = contentRegistry ?? throw new ArgumentNullException(nameof(contentRegistry));
        _accessManager = accessManager ?? throw new ArgumentNullException(nameof(accessManager));
        _objectsRoot = objectsRoot;
        _lua = lua;
        _brushes = brushes ?? new BrushRegistry(contentRegistry);
        _renderStreamer = renderStreamer;
    }

    public void SetBrushRegistry(BrushRegistry brushes)
    {
        _brushes = brushes ?? throw new ArgumentNullException(nameof(brushes));
        _prefabModels.Clear();
        _inlinePrefabMeshes.Clear();
    }

    public void SetRenderStreamer(OctreeChunkStreamer? streamer)
    {
        if (_renderStreamer == streamer) return;
        _renderStreamer = streamer;
        foreach (var ent in _entities.Values)
        {
            ent.VoxelGrid?.UnloadGpuMeshes();
            ent.RenderStreamer = streamer;
        }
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
            RenderStreamer = _renderStreamer,
            RenderContentRegistry = _contentRegistry,
        };

        ApplyPrefabDefinition(entity, prefab);
        AttachPrefabVoxelGrid(entity, prefab);
        entity.SetTransform(position, yawDeg);
        ApplyPrefabLight(entity, prefab);

        if (!string.IsNullOrWhiteSpace(ownerId))
            entity.Access.OwnerId = ownerId.Trim();
        if (!string.IsNullOrWhiteSpace(accessGroup))
            entity.Access.AccessGroup = accessGroup.Trim();

        entity.OnBoundsChanged = UpdateSpatialHash;

        _entities[entityId] = entity;
        _handles[entityId] = new EntityLuaHandle(entity, this);
        UpdateSpatialHash(entity);
        _objectsRoot?.AddChild(entity);

        if (prefab.Ai?.Enabled == true)
            entity.Ai = new NpcAgentComponent(entityId, prefab.Ai, now: Ai.ElapsedSec);

        if (prefab.CompiledScript is not null && prefab.CompiledScript.HasEvent("on_update"))
            _updatingEntities.Add(entity);

        // Allow decoupled subsystems (IO ports, etc.) to hydrate before on_spawn executes.
        OnEntitySpawned?.Invoke(entity, prefab);

        DispatchEntityEvent(entity, "on_spawn");
        return entity;
    }

    public EntityNode SpawnBuildableGrid(
        string rootBrushSpec,
        Vector3 position,
        float yawDeg = 0f,
        int gridRootSize = 16,
        float voxelScale = 1.0f,
        bool enforceConnectivity = true,
        string? ownerId = null,
        string? customName = null,
        string? customId = null,
        string? accessGroup = null)
    {
        var brush = _brushes.Resolve(rootBrushSpec);
        var grid = VoxelGridComponent.CreateBuildableGrid(brush, gridRootSize, voxelScale, enforceConnectivity);
        return RegisterCustomVoxelEntity(
            prefabId: "__grid",
            displayName: string.IsNullOrWhiteSpace(customName) ? $"Grid ({brush.Label})" : customName.Trim(),
            grid: grid,
            position: position,
            yawDeg: yawDeg,
            ownerId: ownerId,
            customId: customId,
            accessGroup: accessGroup);
    }

    public EntityNode SpawnFromModelYaml(
        string modelYaml,
        Vector3 position,
        float yawDeg = 0f,
        float voxelScale = 1.0f,
        bool enforceConnectivity = false,
        string? ownerId = null,
        string? customName = null,
        string? customId = null,
        string? accessGroup = null)
    {
        var model = VoxelModelLoader.ParseYaml(modelYaml);
        var built = VoxelModelLoader.BuildOctree(model, _brushes);
        var grid = VoxelGridComponent.CreateFromBuiltOctree(built, voxelScale, enforceConnectivity);
        return RegisterCustomVoxelEntity(
            prefabId: "__model",
            displayName: string.IsNullOrWhiteSpace(customName) ? "Voxel Model" : customName.Trim(),
            grid: grid,
            position: position,
            yawDeg: yawDeg,
            ownerId: ownerId,
            customId: customId,
            accessGroup: accessGroup);
    }

    public bool PlaceGridVoxel(EntityNode gridEntity, VoxelGridCell cell, string brushSpec)
    {
        if (gridEntity is null || !gridEntity.IsAlive || gridEntity.VoxelGrid is null)
            return false;

        var brush = _brushes.Resolve(brushSpec);
        if (!gridEntity.VoxelGrid.PlaceVoxel(cell, brush))
            return false;

        gridEntity.SyncBoundsFromVoxelGrid();
        if (gridEntity.VoxelGrid.EnforceConnectivity && gridEntity.VoxelGrid.IsConnectivityDirty)
            _dirtyConnectivityGrids.Add(gridEntity);
        return true;
    }

    public bool RemoveGridVoxel(EntityNode gridEntity, VoxelGridCell cell)
    {
        if (gridEntity is null || !gridEntity.IsAlive || gridEntity.VoxelGrid is null)
            return false;

        if (!gridEntity.VoxelGrid.RemoveVoxel(cell))
            return false;

        gridEntity.SyncBoundsFromVoxelGrid();
        if ((gridEntity.VoxelGrid.EnforceConnectivity && gridEntity.VoxelGrid.IsConnectivityDirty)
            || gridEntity.AttachedChildren.Count > 0)
        {
            _dirtyConnectivityGrids.Add(gridEntity);
        }

        return true;
    }

    /// <summary>
    /// Attaches a child entity directly onto an occupied cell of a parent buildable grid.
    /// The child inherits transform updates from the grid and is automatically destroyed on the
    /// next tick if its support cell is removed or disconnected from the grid anchor.
    /// </summary>
    public bool AttachToGrid(
        EntityNode child,
        EntityNode parentGrid,
        VoxelGridCell supportCell,
        Vector3? localOffset = null,
        float localYawDeg = 0f)
    {
        if (child is null || !child.IsAlive || parentGrid is null || !parentGrid.IsAlive)
            return false;
        if (ReferenceEquals(child, parentGrid) || parentGrid.VoxelGrid is null)
            return false;

        // Prevent ancestor/descendant attachment cycles (e.g. B -> A then A -> B)
        for (EntityNode? ancestor = parentGrid.ParentGrid; ancestor is not null; ancestor = ancestor.ParentGrid)
        {
            if (ReferenceEquals(ancestor, child))
                return false;
        }

        if (!parentGrid.VoxelGrid.HasCell(supportCell))
            return false;

        // Detach from any prior grid
        if (child.ParentGrid is not null)
            child.ParentGrid.AttachedChildren.Remove(child);

        child.ParentGrid = parentGrid;
        child.AttachedSupportCell = supportCell;
        child.AttachedLocalOffset = localOffset ?? parentGrid.VoxelGrid.CellToEntityLocalBaseCenter(new VoxelGridCell(supportCell.X, supportCell.Y + 1, supportCell.Z));
        child.AttachedLocalYawDeg = localYawDeg;

        if (!parentGrid.AttachedChildren.Contains(child))
            parentGrid.AttachedChildren.Add(child);

        child.SyncFromParentGrid();
        return true;
    }

    private EntityNode RegisterCustomVoxelEntity(
        string prefabId,
        string displayName,
        VoxelGridComponent grid,
        Vector3 position,
        float yawDeg,
        string? ownerId,
        string? customId,
        string? accessGroup)
    {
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

        var entity = new EntityNode(entityId, prefabId, displayName)
        {
            IsSolid = true,
            StateTable = _lua?.CreateTable(),
            VoxelGrid = grid,
            RenderStreamer = _renderStreamer,
            RenderContentRegistry = _contentRegistry,
        };

        entity.SyncBoundsFromVoxelGrid();
        entity.SetTransform(position, yawDeg);
        if (!string.IsNullOrWhiteSpace(ownerId)) entity.Access.OwnerId = ownerId.Trim();
        if (!string.IsNullOrWhiteSpace(accessGroup)) entity.Access.AccessGroup = accessGroup.Trim();

        entity.OnBoundsChanged = UpdateSpatialHash;
        _entities[entityId] = entity;
        _handles[entityId] = new EntityLuaHandle(entity, this);
        UpdateSpatialHash(entity);
        _objectsRoot?.AddChild(entity);
        OnEntitySpawned?.Invoke(entity, null);
        return entity;
    }

    private readonly HashSet<string> _destroyingEntities = new(StringComparer.OrdinalIgnoreCase);

    public bool Destroy(string entityId)
    {
        if (string.IsNullOrWhiteSpace(entityId))
            return false;

        if (!_entities.TryGetValue(entityId.Trim(), out var entity))
            return false;
        if (!_destroyingEntities.Add(entity.EntityId)) return false;
        try
        {
            // Destroy any entities built directly onto this grid first so downstream systems (IO, Sandbox) clean up cleanly
            if (entity.AttachedChildren.Count > 0)
            {
                var childrenSnapshot = entity.AttachedChildren.ToArray();
                entity.AttachedChildren.Clear();
                for (int i = 0; i < childrenSnapshot.Length; i++)
                {
                    Destroy(childrenSnapshot[i].EntityId);
                }
            }

            if (entity.ParentGrid is not null)
            {
                entity.ParentGrid.AttachedChildren.Remove(entity);
                entity.ParentGrid = null;
                entity.AttachedSupportCell = null;
            }

            OnEntityDestroying?.Invoke(entity);
            DispatchEntityEvent(entity, "on_destroy");
            Animations.CancelForTarget($"entity:{entity.EntityId}");
            ClearEntityStaticLight(entity);
            PointLights?.ClearEntityLight(entity.EntityId);

            entity.IsAlive = false;
            entity.OnBoundsChanged = null;

            _entities.Remove(entity.EntityId);
            _handles.Remove(entity.EntityId);
            _updatingEntities.Remove(entity);
            _dirtyConnectivityGrids.Remove(entity);
            RemoveFromSpatialHash(entity);
            _objectsRoot?.RemoveChild(entity);
            entity.Unload();
            return true;
        }
        finally { _destroyingEntities.Remove(entity.EntityId); }
    }

    public void ClearAll()
    {
        Animations.Clear();
        var ids = _entities.Keys.ToArray();
        for (int i = 0; i < ids.Length; i++)
            Destroy(ids[i]);
        Animations.Clear();
        _nextEntityNumber = 0;
    }

    /// <summary>
    /// Restores a previously persisted entity with its exact ID, transform, visuals, tags, access profile,
    /// optional voxel grid, and state table without firing on_spawn. Fires OnEntitySpawned so IO ports hydrate.
    /// </summary>
    public EntityNode RestoreEntity(
        string entityId,
        string prefabId,
        string displayName,
        Vector3 position,
        float yawDeg,
        Vector3 scale,
        Vector3 localSize,
        Vector3 localOffset,
        bool isSolid,
        bool isVisible,
        Color color,
        bool isEmissive,
        string visualShape,
        Vector3 visualScale,
        Vector3 visualOffset,
        IEnumerable<string>? tags,
        string? ownerId,
        string? accessGroup,
        ActorPermission? defaultPermissions,
        IReadOnlyDictionary<string, ActorPermission>? grants,
        IReadOnlyDictionary<string, ActorPermission>? revokes,
        VoxelGridComponent? voxelGrid = null,
        bool replica = false)
    {
        if (string.IsNullOrWhiteSpace(entityId))
            throw new ArgumentException("Restored entity ID cannot be empty.", nameof(entityId));

        string id = entityId.Trim();
        if (_entities.ContainsKey(id))
            Destroy(id);

        if (id.StartsWith("ent_", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(id.AsSpan(4), out long parsedNum) && parsedNum > _nextEntityNumber)
        {
            _nextEntityNumber = parsedNum;
        }

        PrefabDefinition? prefab = null;
        if (!string.IsNullOrWhiteSpace(prefabId) &&
            !prefabId.StartsWith("__", StringComparison.Ordinal))
        {
            _contentRegistry.TryGetPrefab(prefabId, out prefab);
        }

        string? resolvedModel = !string.IsNullOrWhiteSpace(prefab?.Visual?.Model)
            ? prefab!.Visual!.Model!.Trim()
            : (!string.IsNullOrWhiteSpace(prefab?.Animation?.Model) && ModelAssetCache.IsSupportedModelExtension(prefab.Animation.Model)
                ? prefab!.Animation!.Model!.Trim()
                : (prefab is not null && ModelAssetCache.IsSupportedModelExtension(prefab.Model) ? prefab.Model!.Trim() : null));

        var entity = new EntityNode(id, string.IsNullOrWhiteSpace(prefabId) ? "__entity" : prefabId.Trim(), displayName)
        {
            IsSolid = isSolid,
            IsReplica = replica,
            Color = color,
            IsEmissive = isEmissive,
            DrawWireframeBorder = prefab?.Visual?.WireframeBorder ?? string.IsNullOrWhiteSpace(resolvedModel),
            VisualShape = string.IsNullOrWhiteSpace(visualShape) ? "box" : visualShape,
            VisualTexture = prefab?.Visual?.ResolveTextureSpec(),
            VisualActiveTexture = prefab?.Visual?.ResolveActiveTextureSpec(),
            VisualEmissiveTexture = prefab?.Visual?.EmissiveTexture,
            VisualLabel = string.IsNullOrWhiteSpace(prefab?.Visual?.Label) ? null : prefab!.Visual!.Label!.Trim(),
            VisualModel = resolvedModel,
            VisualMtlOverride = string.IsNullOrWhiteSpace(prefab?.Visual?.Mtl) ? null : prefab!.Visual!.Mtl!.Trim(),
            VisualScale = visualScale,
            VisualOffset = visualOffset,
            VoxelVisuals = prefab is not null && prefab.Voxels.Count > 0 ? prefab.Voxels : null,
            PrefabScript = replica ? null : prefab?.CompiledScript,
            StateTable = _lua?.CreateTable(),
            VoxelGrid = voxelGrid,
            RenderStreamer = _renderStreamer,
            RenderContentRegistry = _contentRegistry,
        };

        if (!isVisible)
            entity.Hide();

        entity.Scale = scale;
        entity.SetLocalBounds(localSize, localOffset);
        entity.SetTransform(position, yawDeg);

        if (voxelGrid is not null)
            entity.SyncBoundsFromVoxelGrid();

        if (prefab is not null)
        {
            ApplyPrefabEffects(entity, prefab);

            if (prefab.Animation is not null)
                entity.EnsureSkeletalAnimation().Configure(prefab.Animation);

            if (!replica && (prefab.Clothing is { Count: > 0 } || prefab.Equipment is { Count: > 0 }))
                entity.EnsureEquipment().ApplyPrefabDefaults(prefab.Clothing, prefab.Equipment);

            if (!replica)
                ApplyPrefabLight(entity, prefab);
        }

        if (tags is not null)
        {
            foreach (var tag in tags)
                entity.AddTag(tag);
        }

        entity.Access.OwnerId = string.IsNullOrWhiteSpace(ownerId) ? null : ownerId.Trim();
        entity.Access.AccessGroup = string.IsNullOrWhiteSpace(accessGroup) ? null : accessGroup.Trim();
        entity.Access.DefaultPermissions = defaultPermissions;

        if (grants is not null)
        {
            foreach (var kv in grants)
                entity.Access.Grant(kv.Key, kv.Value);
        }

        if (revokes is not null)
        {
            foreach (var kv in revokes)
                entity.Access.Revoke(kv.Key, kv.Value);
        }

        entity.OnBoundsChanged = UpdateSpatialHash;

        _entities[id] = entity;
        _handles[id] = new EntityLuaHandle(entity, this);
        UpdateSpatialHash(entity);
        _objectsRoot?.AddChild(entity);

        if (!replica && prefab?.Ai?.Enabled == true)
            entity.Ai = new NpcAgentComponent(id, prefab.Ai, now: Ai.ElapsedSec);

        if (entity.PrefabScript is not null && entity.PrefabScript.HasEvent("on_update"))
            _updatingEntities.Add(entity);

        OnEntitySpawned?.Invoke(entity, prefab);
        return entity;
    }

    public DynValue InvokeOnSave(EntityNode entity)
    {
        if (entity is null || !entity.IsAlive || entity.PrefabScript is null || !entity.PrefabScript.HasEvent("on_save"))
            return DynValue.Nil;

        var ctx = new EntityScriptContext("on_save", GetHandle(entity), entity.StateTable);
        return entity.PrefabScript.TryInvokeReturning("on_save", out var result, ctx) ? result : DynValue.Nil;
    }

    public void InvokeOnLoad(EntityNode entity, DynValue? customData = null)
    {
        if (entity is null || !entity.IsAlive || entity.PrefabScript is null || !entity.PrefabScript.HasEvent("on_load"))
            return;

        var ctx = new EntityScriptContext("on_load", GetHandle(entity), entity.StateTable);
        if (customData is not null && !customData.IsNil())
            entity.PrefabScript.TryInvokeReturning("on_load", out _, ctx, customData);
        else
            entity.PrefabScript.TryInvoke("on_load", ctx);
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
    internal Dictionary<string, EntityNode>.ValueCollection RenderEntities => _entities.Values;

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

        var results = new List<EntityNode>();
        QuerySphere(center, radius, results);
        return results;
    }

    public void QuerySphere(Vector3 center, float radius, List<EntityNode> destination)
    {
        destination.Clear();
        if (radius < 0f || _entities.Count == 0)
            return;

        var rVec = new Vector3(radius);
        var minCell = ToCell(center - rVec);
        var maxCell = ToCell(center + rVec);
        float radiusSq = radius * radius;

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
                        if (!entity.IsAlive)
                            continue;
                        seen ??= [];
                        if (!seen.Add(entity))
                            continue;

                        if (DistanceSqPointToAabb(center, entity.WorldBoundsMin, entity.WorldBoundsMax) <= radiusSq)
                            destination.Add(entity);
                    }
                }
            }
        }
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
    public void CollectSolidBoxesInAabb(Vector3 min, Vector3 max, List<SolidColliderBox> destination, EntityNode? ignoredEntity = null)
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
                        if (!entity.IsAlive || !entity.IsSolid || ReferenceEquals(entity, ignoredEntity))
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

            if (!IntersectRayAabb(origin, dir, entity.WorldBoundsMin, entity.WorldBoundsMax, bestDist, out float tEnter, out var normal))
                return;

            if (entity.VoxelGrid is not null)
            {
                if (entity.VoxelGrid.TryRaycastLocal(entity.Position, entity.RotationEulerDeg, origin, dir, bestDist, out var vHit)
                    && vHit.Distance >= 0f
                    && vHit.Distance < bestDist)
                {
                    bestDist = vHit.Distance;
                    found = true;
                    bestHit = new EntityRaycastHit(entity, vHit.WorldHitPoint, vHit.WorldNormal, vHit.Distance, vHit.HitCell, vHit.AdjacentCell);
                }
                return;
            }

            if (tEnter >= 0f && tEnter < bestDist)
            {
                bestDist = tEnter;
                found = true;
                bestHit = new EntityRaycastHit(entity, origin + (dir * tEnter), normal, tEnter);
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
                TerrainHit: null,
                HitCell: entityHit.HitCell,
                AdjacentCell: entityHit.AdjacentCell);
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
        if (!float.IsFinite(dt) || dt <= 0f)
            return;

        // Next-tick structural connectivity prune for buildable grids whose cells were removed
        if (_dirtyConnectivityGrids.Count > 0)
        {
            var dirtySnapshot = _dirtyConnectivityGrids.ToArray();
            _dirtyConnectivityGrids.Clear();

            for (int i = 0; i < dirtySnapshot.Length; i++)
            {
                var grid = dirtySnapshot[i];
                if (!grid.IsAlive || grid.VoxelGrid is null)
                    continue;

                var prune = grid.VoxelGrid.EvaluateConnectivityPrune();
                if (prune.DestroyWholeGrid)
                {
                    Destroy(grid.EntityId);
                    continue;
                }

                if (prune.PrunedCells.Count > 0)
                    grid.SyncBoundsFromVoxelGrid();

                // Destroy any child entities whose support cell is no longer present in the grid
                if (grid.AttachedChildren.Count > 0)
                {
                    var children = grid.AttachedChildren.ToArray();
                    for (int c = 0; c < children.Length; c++)
                    {
                        var child = children[c];
                        if (!child.IsAlive)
                            continue;
                        if (child.AttachedSupportCell.HasValue && !grid.VoxelGrid.HasCell(child.AttachedSupportCell.Value))
                            Destroy(child.EntityId);
                    }
                }
            }
        }

        if (_updatingEntities.Count > 0)
        {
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

        Ai.Tick(dt, this, _entities, _contentRegistry, _renderStreamer);

        if (_entities.Count > 0)
        {
            foreach (var ent in _entities.Values)
            {
                if (ent.IsAlive && ent.SkeletalAnimation is { HasActiveClip: true } skeletal)
                    skeletal.Tick(dt);
            }
        }

        Animations.Tick(dt);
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

    internal static (
        float Radius,
        float Intensity,
        bool Loud,
        List<string>? Tags,
        string? ActorId,
        string? TargetId,
        string? EntityId,
        string? SituationId,
        string? ItemId) ParseStimulusOptions(DynValue? opts, string? defaultActorId = null, string? defaultEntityId = null)
    {
        float radius = 20f;
        float intensity = 0.5f;
        bool loud = false;
        List<string>? tags = null;
        string? actorId = defaultActorId;
        string? targetId = null;
        string? entityId = defaultEntityId;
        string? situationId = null;
        string? itemId = null;

        if (opts is { Type: DataType.Table, Table: var tbl })
        {
            if (tbl.Get("radius").Type == DataType.Number) radius = (float)tbl.Get("radius").Number;
            if (tbl.Get("intensity").Type == DataType.Number) intensity = (float)tbl.Get("intensity").Number;
            if (tbl.Get("loud").Type == DataType.Boolean) loud = tbl.Get("loud").Boolean;

            string? ReadOptString(string key, string? fallback)
            {
                var v = tbl.Get(key);
                return v.Type == DataType.String && !string.IsNullOrWhiteSpace(v.String) ? v.String.Trim() : fallback;
            }

            actorId = ReadOptString("actorId", actorId);
            targetId = ReadOptString("targetId", targetId);
            entityId = ReadOptString("entityId", entityId);
            situationId = ReadOptString("situationId", situationId);
            itemId = ReadOptString("itemId", itemId);

            var tagsVal = tbl.Get("tags");
            if (tagsVal.Type == DataType.Table)
            {
                tags = [];
                foreach (var item in tagsVal.Table.Values)
                {
                    if (item.Type == DataType.String && !string.IsNullOrWhiteSpace(item.String))
                        tags.Add(item.String);
                }
            }
        }

        return (radius, intensity, loud, tags, actorId, targetId, entityId, situationId, itemId);
    }

    [LuaBindingGroup("Entities and world raycasts")]
    [LuaBinding("Entities.Spawn", "prefabId:string;x:number;y:number;z:number;opts?:any|nil", "EntityLuaHandle", "spawn.")]
    [LuaBinding("Entities.SpawnBuildableGrid", "brushSpec:string;x:number;y:number;z:number;opts?:any|nil", "EntityLuaHandle", "spawn buildable grid.")]
    [LuaBinding("Entities.SpawnModelYaml", "yamlText:string;x:number;y:number;z:number;opts?:any|nil", "EntityLuaHandle", "spawn model yaml.")]
    [LuaBinding("Entities.AttachToGrid", "childOrId:any;gridOrId:any;sx:integer;sy:integer;sz:integer;opts?:any|nil", "boolean", "attach to grid.")]
    [LuaBinding("Entities.Destroy", "entityOrId:any", "boolean", "destroy.")]
    [LuaBinding("Entities.Get", "entityId:string", "EntityLuaHandle|nil", "get.")]
    [LuaBinding("Entities.Count", "", "integer", "count.")]
    [LuaBinding("Entities.GetAll", "", "EntityLuaHandle[]", "get all.")]
    [LuaBinding("Entities.QueryRadius", "x:number;y:number;z:number;radius:number", "EntityLuaHandle[]", "query radius.")]
    [LuaBinding("Entities.FindByPrefab", "prefabId:string", "EntityLuaHandle[]", "find by prefab.")]
    [LuaBinding("Entities.FindByTag", "tag:string", "EntityLuaHandle[]", "find by tag.")]
    [LuaBinding("Entities.Interact", "entityOrId:any;actorId?:string|nil", "boolean, string|nil", "interact.")]
    [LuaBinding("Entities.EmitStimulus", "x:number;y:number;z:number;kind:string;opts?:table|nil", "void", "Emit a world stimulus at (x, y, z) into the AI StimulusBus.")]
    [LuaBinding("Entities.SnapToGrid", "x:number;y:number;z:number;nx?:number|nil;ny?:number|nil;nz?:number|nil", "number, number, number", "snap to grid.")]
    [LuaBinding("Entities.GetPrefabIds", "", "string[]", "get prefab ids.")]
    [LuaBinding("World.Raycast", "ox:number;oy:number;oz:number;dx:number;dy:number;dz:number;maxDist?:number|nil;opts?:RaycastOptions|nil", "RaycastHit|nil", "raycast.")]
    [LuaBinding("World.RaycastFromCamera", "maxDist?:number|nil;opts?:RaycastOptions|nil", "RaycastHit|nil", "raycast from camera.")]
    [LuaBindingType(typeof(EntityLuaHandle))]
    [LuaBindingType(typeof(EntityScriptContext))]
    [LuaBindingType(typeof(AiActionView))]
    public void BindLua(
        LuaState lua,
        OctreeChunkStreamer? streamer = null,
        Func<Camera3D>? cameraProvider = null)
    {
        ArgumentNullException.ThrowIfNull(lua);

        lua.RegisterType<EntityLuaHandle>();
        lua.RegisterType<EntityScriptContext>();
        lua.RegisterType<AiActionView>();
        CompositeMaterialLuaBindings.Install(lua.Global.Globals, LayeredTextureCompositor.ComposeKey);
        AnimationLuaBindings.Install(lua.Global.Globals, Animations, this);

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

        lua.RegisterFunction("Entities.SpawnBuildableGrid", new Func<string, double, double, double, DynValue?, EntityLuaHandle>((brushSpec, x, y, z, opts) =>
        {
            float yaw = 0f;
            int gridRootSize = 16;
            float voxelScale = 1.0f;
            bool enforceConnectivity = true;
            string? owner = null;
            string? name = null;
            string? customId = null;
            string? group = null;

            if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
            {
                var t = opts.Table;
                var yv = t.Get("yaw"); if (yv.Type == DataType.Number) yaw = (float)yv.Number;
                var rs = t.Get("rootSize"); if (rs.Type == DataType.Number) gridRootSize = (int)rs.Number;
                var vs = t.Get("voxelScale"); if (vs.Type == DataType.Number) voxelScale = (float)vs.Number;
                var ec = t.Get("enforceConnectivity"); if (!ec.IsNil()) enforceConnectivity = ec.CastToBool();
                var ov = t.Get("owner"); if (ov.Type == DataType.String) owner = ov.String;
                var nv = t.Get("name"); if (nv.Type == DataType.String) name = nv.String;
                var iv = t.Get("id"); if (iv.Type == DataType.String) customId = iv.String;
                var gv = t.Get("group"); if (gv.Type == DataType.String) group = gv.String;
            }

            try
            {
                var ent = SpawnBuildableGrid(brushSpec, new Vector3((float)x, (float)y, (float)z), yaw, gridRootSize, voxelScale, enforceConnectivity, owner, name, customId, group);
                return GetHandle(ent);
            }
            catch (Exception ex)
            {
                throw new ScriptRuntimeException(ex.Message);
            }
        }));

        lua.RegisterFunction("Entities.SpawnModelYaml", new Func<string, double, double, double, DynValue?, EntityLuaHandle>((yamlText, x, y, z, opts) =>
        {
            float yaw = 0f;
            float voxelScale = 1.0f;
            bool enforceConnectivity = false;
            string? owner = null;
            string? name = null;
            string? customId = null;
            string? group = null;

            if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
            {
                var t = opts.Table;
                var yv = t.Get("yaw"); if (yv.Type == DataType.Number) yaw = (float)yv.Number;
                var vs = t.Get("voxelScale"); if (vs.Type == DataType.Number) voxelScale = (float)vs.Number;
                var ec = t.Get("enforceConnectivity"); if (!ec.IsNil()) enforceConnectivity = ec.CastToBool();
                var ov = t.Get("owner"); if (ov.Type == DataType.String) owner = ov.String;
                var nv = t.Get("name"); if (nv.Type == DataType.String) name = nv.String;
                var iv = t.Get("id"); if (iv.Type == DataType.String) customId = iv.String;
                var gv = t.Get("group"); if (gv.Type == DataType.String) group = gv.String;
            }

            try
            {
                var ent = SpawnFromModelYaml(yamlText, new Vector3((float)x, (float)y, (float)z), yaw, voxelScale, enforceConnectivity, owner, name, customId, group);
                return GetHandle(ent);
            }
            catch (Exception ex)
            {
                throw new ScriptRuntimeException(ex.Message);
            }
        }));

        lua.RegisterFunction("Entities.AttachToGrid", new Func<DynValue, DynValue, int, int, int, DynValue?, bool>((childOrId, gridOrId, sx, sy, sz, opts) =>
        {
            var child = ResolveLuaEntity(childOrId);
            var grid = ResolveLuaEntity(gridOrId);
            if (child is null || grid is null)
                return false;

            Vector3? localOffset = null;
            float localYaw = 0f;
            if (opts is not null && opts.Type == DataType.Table && opts.Table is not null)
            {
                var t = opts.Table;
                var yv = t.Get("yaw"); if (yv.Type == DataType.Number) localYaw = (float)yv.Number;
                var ox = t.Get("offsetX");
                var oy = t.Get("offsetY");
                var oz = t.Get("offsetZ");
                if (ox.Type == DataType.Number && oy.Type == DataType.Number && oz.Type == DataType.Number)
                    localOffset = new Vector3((float)ox.Number, (float)oy.Number, (float)oz.Number);
            }

            return AttachToGrid(child, grid, new VoxelGridCell(sx, sy, sz), localOffset, localYaw);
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

        lua.RegisterFunction("Entities.EmitStimulus", new Action<double, double, double, string, DynValue?>((x, y, z, kind, opts) =>
        {
            if (string.IsNullOrWhiteSpace(kind) || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                return;

            var parsed = ParseStimulusOptions(opts);
            Ai.EmitStimulus(
                kind: kind.Trim(),
                tags: parsed.Tags,
                worldPos: new Vector3((float)x, (float)y, (float)z),
                radius: parsed.Radius,
                loud: parsed.Loud,
                intensity: parsed.Intensity,
                actorId: parsed.ActorId,
                targetId: parsed.TargetId,
                entityId: parsed.EntityId,
                situationId: parsed.SituationId,
                itemId: parsed.ItemId);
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
            {
                var terrain = hit.TerrainHit.Value;
                tbl["face"] = terrain.Face.ToString();
                tbl["depth"] = terrain.Path.Depth;
                tbl["chunkX"] = terrain.ChunkCoord.X;
                tbl["chunkY"] = terrain.ChunkCoord.Y;
                tbl["chunkZ"] = terrain.ChunkCoord.Z;
                tbl["leafX"] = terrain.LeafMin.X;
                tbl["leafY"] = terrain.LeafMin.Y;
                tbl["leafZ"] = terrain.LeafMin.Z;
                tbl["leafSize"] = terrain.LeafSize;

                var pathTable = lua.CreateTable();
                var segments = terrain.Path.Segments;
                for (int i = 0; i < segments.Length; i++)
                    pathTable[i + 1] = segments[i];
                tbl["path"] = pathTable;
            }
            if (hit.HitCell.HasValue)
            {
                tbl["hitCellX"] = hit.HitCell.Value.X;
                tbl["hitCellY"] = hit.HitCell.Value.Y;
                tbl["hitCellZ"] = hit.HitCell.Value.Z;
            }
            if (hit.AdjacentCell.HasValue)
            {
                tbl["adjacentCellX"] = hit.AdjacentCell.Value.X;
                tbl["adjacentCellY"] = hit.AdjacentCell.Value.Y;
                tbl["adjacentCellZ"] = hit.AdjacentCell.Value.Z;
            }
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

    private void AttachPrefabVoxelGrid(EntityNode entity, PrefabDefinition prefab)
    {
        if (_prefabBrushRevision != _brushes.Revision)
        {
            _prefabBrushRevision = _brushes.Revision;
            _prefabModels.Clear();
            _inlinePrefabMeshes.Clear();
        }
        float voxelScale = prefab.VoxelScale > 0.001f ? prefab.VoxelScale : 1.0f;
        VoxelGridCell? explicitAnchor = prefab.AnchorCell is { Length: >= 3 } ac
            ? new VoxelGridCell(ac[0], ac[1], ac[2])
            : null;

        if (!string.IsNullOrWhiteSpace(prefab.Model) && !ModelAssetCache.IsSupportedModelExtension(prefab.Model))
        {
            string path = prefab.Model.Trim();
            var fileSystem = AssetLoader.MountedFileSystem;
            var fileInfo = fileSystem?.GetFileInfo(path);
            if (fileSystem is not null && fileInfo is not null)
            {
                if (!_prefabModels.TryGetValue(path, out var model) || model.FileSystem != fileSystem || model.Info != fileInfo)
                {
                    model = new PrefabModel(fileSystem, fileInfo, VoxelModelLoader.ParseYaml(fileSystem.ReadAllText(path)));
                    _prefabModels[path] = model;
                }
                int minRoot = prefab.IsGridPrefab ? Math.Max(1, prefab.GridRootSize) : 1;
                var built = VoxelModelLoader.BuildOctree(model.Data, _brushes, minRoot);
                if (!model.Meshes.TryGetValue(minRoot, out var sharedMesh))
                    model.Meshes.Add(minRoot, sharedMesh = new VoxelGridComponent.SharedPrefabMesh());
                entity.VoxelGrid = VoxelGridComponent.CreateFromBuiltOctree(built, voxelScale, prefab.EffectiveEnforceConnectivity, explicitAnchor);
                entity.VoxelGrid.UseSharedPrefabMesh(sharedMesh);
                entity.SyncBoundsFromVoxelGrid();
                return;
            }
        }

        if (prefab.Voxels is { Count: > 0 })
        {
            int minRoot = prefab.IsGridPrefab ? Math.Max(1, prefab.GridRootSize) : 1;
            var built = VoxelModelLoader.BuildFromVoxelEntries(prefab.Voxels, _brushes, minRoot);
            entity.VoxelGrid = VoxelGridComponent.CreateFromBuiltOctree(built, voxelScale, prefab.EffectiveEnforceConnectivity, explicitAnchor);
            if (!_inlinePrefabMeshes.TryGetValue(prefab, out var sharedMesh))
                _inlinePrefabMeshes.Add(prefab, sharedMesh = new VoxelGridComponent.SharedPrefabMesh());
            entity.VoxelGrid.UseSharedPrefabMesh(sharedMesh);
            entity.SyncBoundsFromVoxelGrid();
            return;
        }

        if (prefab.IsGridPrefab)
        {
            var defaultBrush = _brushes.Resolve("stone");
            entity.VoxelGrid = VoxelGridComponent.CreateBuildableGrid(defaultBrush, prefab.GridRootSize, voxelScale, prefab.EffectiveEnforceConnectivity);
            entity.SyncBoundsFromVoxelGrid();
        }
    }

    private static void ApplyPrefabEffects(EntityNode entity, PrefabDefinition prefab)
    {
        if (prefab.Effects is not { Count: > 0 })
            return;

        foreach (var spec in prefab.Effects)
        {
            string id = string.IsNullOrWhiteSpace(spec.Id) ? "default" : spec.Id.Trim();
            string type = string.IsNullOrWhiteSpace(spec.Type) ? "fire" : spec.Type.Trim();
            var offset = spec.Offset is { Length: >= 3 } o
                ? new Vector3(o[0], o[1], o[2])
                : Vector3.Zero;

            entity.VisualEffects[id] = new EntityVisualEffect
            {
                Id = id,
                Type = type,
                Offset = offset,
                Width = MathF.Max(0.02f, spec.Width),
                Height = MathF.Max(0.02f, spec.Height),
                Intensity = Math.Clamp(spec.Intensity, 0f, 1.5f),
                Enabled = spec.Enabled,
                CoreColor = EntityVisualEffect.ParseColorVec3(spec.Colors?.Core, FireShader.DefaultCoreColor),
                MidColor = EntityVisualEffect.ParseColorVec3(spec.Colors?.Mid, FireShader.DefaultMidColor),
                TipColor = EntityVisualEffect.ParseColorVec3(spec.Colors?.Tip, FireShader.DefaultTipColor),
            };
        }
    }

    private void ApplyPrefabLight(EntityNode entity, PrefabDefinition prefab)
    {
        if (prefab.Light is not { } spec)
            return;

        var color = EntityVisualEffect.ParseColorVec3(spec.Color, new Vector3(1f, 0.9f, 0.7f));
        var offset = spec.Offset is { Length: >= 3 } o
            ? new Vector3(o[0], o[1], o[2])
            : new Vector3(0f, 0.5f, 0f);

        PointLights?.SetEntityLight(entity, color, spec.Intensity, spec.Radius, offset, spec.Enabled);
        if (spec.StaticLevel > 0 && spec.Enabled)
            SetEntityStaticLight(entity, spec.StaticLevel, offset);
    }

    internal void SetEntityStaticLight(EntityNode entity, int level, Vector3 offset)
    {
        if (entity.StaticLightLevel > 0)
            _renderStreamer?.LightEngine.ClearStaticLight(entity.Position + entity.StaticLightOffset);

        if (level > 0)
        {
            int clamped = Math.Clamp(level, 1, 15);
            entity.StaticLightLevel = clamped;
            entity.StaticLightOffset = offset;
            _renderStreamer?.LightEngine.SetStaticLight(entity.Position + offset, clamped);
        }
        else
        {
            entity.StaticLightLevel = 0;
            entity.StaticLightOffset = Vector3.Zero;
        }
    }

    internal void ClearEntityStaticLight(EntityNode entity)
    {
        if (entity.StaticLightLevel > 0)
        {
            _renderStreamer?.LightEngine.ClearStaticLight(entity.Position + entity.StaticLightOffset);
            entity.StaticLightLevel = 0;
            entity.StaticLightOffset = Vector3.Zero;
        }
    }

    private static void ApplyPrefabDefinition(EntityNode entity, PrefabDefinition prefab)
    {
        ApplyPrefabEffects(entity, prefab);
        if (prefab.Tags is { Count: > 0 })
        {
            foreach (var tag in prefab.Tags)
                entity.AddTag(tag);
        }

        if (prefab.Voxels is { Count: > 0 })
            entity.VoxelVisuals = prefab.Voxels;

        string? modelPath = prefab.Visual?.Model;
        if (string.IsNullOrWhiteSpace(modelPath) && ModelAssetCache.IsSupportedModelExtension(prefab.Animation?.Model))
            modelPath = prefab.Animation!.Model;
        if (string.IsNullOrWhiteSpace(modelPath) && ModelAssetCache.IsSupportedModelExtension(prefab.Model))
            modelPath = prefab.Model;

        if (prefab.Visual is not null)
        {
            entity.VisualShape = string.IsNullOrWhiteSpace(prefab.Visual.Shape) ? "box" : prefab.Visual.Shape.Trim();
            entity.IsEmissive = prefab.Visual.Emissive;
            entity.DrawWireframeBorder = prefab.Visual.WireframeBorder ?? string.IsNullOrWhiteSpace(modelPath);
            entity.VisualTexture = prefab.Visual.ResolveTextureSpec();
            entity.VisualActiveTexture = prefab.Visual.ResolveActiveTextureSpec();
            entity.VisualEmissiveTexture = prefab.Visual.EmissiveTexture;
            entity.VisualLabel = string.IsNullOrWhiteSpace(prefab.Visual.Label) ? null : prefab.Visual.Label.Trim();
            entity.VisualModel = string.IsNullOrWhiteSpace(modelPath) ? null : modelPath.Trim();
            entity.VisualMtlOverride = string.IsNullOrWhiteSpace(prefab.Visual.Mtl) ? null : prefab.Visual.Mtl.Trim();

            if (prefab.Visual.Scale is { Length: >= 3 } vs)
                entity.VisualScale = new Vector3(vs[0], vs[1], vs[2]);
            else if (prefab.Visual.Scale is { Length: 1 } vs1)
                entity.VisualScale = new Vector3(vs1[0], vs1[0], vs1[0]);

            if (prefab.Visual.Offset is { Length: >= 3 } vo)
                entity.VisualOffset = new Vector3(vo[0], vo[1], vo[2]);

            if (prefab.Visual.MaterialColors is { Count: > 0 } matColors)
            {
                var dict = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in matColors)
                {
                    if (kv.Value is { Length: >= 3 } rgba)
                    {
                        dict[kv.Key] = new Color(
                            Math.Clamp(rgba[0], 0, 255),
                            Math.Clamp(rgba[1], 0, 255),
                            Math.Clamp(rgba[2], 0, 255),
                            rgba.Length >= 4 ? Math.Clamp(rgba[3], 0, 255) : 255);
                    }
                }
                if (dict.Count > 0)
                    entity.VisualMaterialColors = dict;
            }

            if (prefab.Visual.Color is { Length: >= 3 } c)
            {
                entity.Color = new Color(
                    Math.Clamp(c[0], 0, 255),
                    Math.Clamp(c[1], 0, 255),
                    Math.Clamp(c[2], 0, 255),
                    c.Length >= 4 ? Math.Clamp(c[3], 0, 255) : 255);
            }
        }
        else if (!string.IsNullOrWhiteSpace(modelPath))
        {
            entity.VisualModel = modelPath.Trim();
            entity.DrawWireframeBorder = false;
        }
        else if (prefab.Voxels is { Count: > 0 })
        {
            entity.VisualShape = "voxels";
        }

        if (prefab.Animation is not null)
            entity.EnsureSkeletalAnimation().Configure(prefab.Animation);

        if (prefab.Clothing is { Count: > 0 } || prefab.Equipment is { Count: > 0 })
            entity.EnsureEquipment().ApplyPrefabDefaults(prefab.Clothing, prefab.Equipment);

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
        else if (!string.IsNullOrWhiteSpace(entity.VisualModel))
        {
            var modelAsset = ModelAssetCache.Shared.GetOrLoad(
                entity.VisualModel,
                ensureGpu: false,
                entity.VisualMtlOverride,
                entity.VisualMaterialColors);
            if (modelAsset is not null)
            {
                var span = modelAsset.BoundsMax - modelAsset.BoundsMin;
                var scaled = new Vector3(
                    MathF.Max(0.2f, span.X * entity.VisualScale.X),
                    MathF.Max(0.2f, span.Y * entity.VisualScale.Y),
                    MathF.Max(0.2f, span.Z * entity.VisualScale.Z));
                entity.SetLocalBounds(scaled, new Vector3(0f, scaled.Y * 0.5f, 0f));
            }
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
