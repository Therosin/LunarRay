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
using System.Runtime.InteropServices;
using LunarRay.Assets;
using LunarRay.Core.Entities;
using LunarRay.Core.Rendering;
using LunarRay.FileSystem;
using LunarRay.Core.World.Content;
using LunarRay.Lua;
using MoonSharp.Interpreter;
using Raylib_cs;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.World;

/// <summary>
/// A single deterministically placed biome prop (e.g. tree or boulder) in a chunk column.
/// Never serialized unless harvested, removed, or converted into an entity.
/// </summary>
public readonly record struct BiomePropInstance(
    string Id,
    string RuleId,
    string ModelPath,
    int ChunkX,
    int ChunkZ,
    Vector3 Position,
    float YawDeg,
    float VoxelScale,
    float UniformScale,
    Vector3 WorldBoundsMin,
    Vector3 WorldBoundsMax);

public readonly record struct BiomePropRaycastHit(
    BiomePropInstance Prop,
    float Distance,
    Vector3 HitPoint);

/// <summary>
/// Deterministic, chunk-seeded biome prop scatterer and instanced-prototype renderer with
/// delta-only persistence (<c>prop_deltas.json</c>). Untouched forests serialize zero bytes
/// and share compiled AssetStudio GPU mesh prototypes across all instances.
/// </summary>
public sealed class BiomePropManager : IDisposable
{
    /// <summary>Tag placed on entities created by <see cref="ConvertToEntity"/>; persistence reconciles removals from it.</summary>
    public const string ConversionTagPrefix = "prop_delta:";

    private static readonly Logger _logger = new("BiomePropManager");

    private sealed class PropPrototype : IDisposable
    {
        public required string ModelPath { get; init; }
        public required Vector3 ModelOriginOffset { get; init; }
        public required Vector3 LocalMin { get; init; }
        public required Vector3 LocalMax { get; init; }
        public required float HorizontalRadius { get; init; }
        public List<VoxelDrawMesh> GpuMeshes { get; } = [];
        public List<Matrix4x4> VisibleTransforms { get; } = [];
        public bool GpuBuilt { get; set; }
        public bool HasCutout { get; set; }
        public bool HasTranslucent { get; set; }
        public bool OwnsGpuMeshes { get; set; } = true;
        public SurfaceMesh? CpuMesh { get; set; }
        public LoadedModelAsset? ModelAsset { get; set; }

        public void UnloadGpu()
        {
            if (OwnsGpuMeshes && GpuMeshes.Count > 0 && Raylib.IsWindowReady())
            {
                for (int i = 0; i < GpuMeshes.Count; i++)
                    GpuMeshes[i].Dispose();
            }
            GpuMeshes.Clear();
            GpuBuilt = false;
        }

        public void Dispose()
        {
            UnloadGpu();
            CpuMesh = null;
        }
    }

    private readonly OctreeChunkStreamer? _streamer;
    private readonly WorldContentRegistry? _contentRegistry;
    private readonly BrushRegistry _brushes;
    private readonly EntityManager? _entities;

    private readonly Dictionary<string, PropPrototype> _prototypes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedModels = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<BiomeAssetDefinition, string?[]> _ruleIds = new();
    private readonly Dictionary<(int X, int Z), List<BiomePropInstance>> _chunkProps = new();
    private VirtualFileSystem? _assetsMount;
    private float? _maxHorizontalReach;
    private readonly HashSet<string> _removedPropIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(PropPrototype Prototype, Matrix4x4 Transform)> _translucentProps = [];
    private readonly List<PropPrototype> _visiblePrototypes = [];

    private int _cachedSeed = int.MinValue;
    private long _cachedEpoch = -1;
    private long _cachedMaterialRevision = -1;
    private readonly List<(int X, int Z)> _columnOffsets = [];
    private (int X, int Z) _columnFocus;
    private int _columnRadius;
    private int _nextColumn;
    private const int NewColumnsPerFrame = 12;
    private const int MaxRadiusQueryColumns = 256;
    private bool _enabled = true;
    private float _renderDistance = 96.0f;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            ShadowRevision++;
        }
    }

    public float RenderDistance
    {
        get => _renderDistance;
        set
        {
            float distance = float.IsFinite(value) ? Math.Clamp(value, 24f, 320f) : 96f;
            if (_renderDistance == distance) return;
            _renderDistance = distance;
            ShadowRevision++;
        }
    }

    public int RemovedCount => _removedPropIds.Count;
    public int CachedChunkColumnCount => _chunkProps.Count;
    public int VisiblePropCount { get; private set; }
    public int LastDrawCalls { get; private set; }
    internal long ShadowRevision { get; private set; }

    public long ComputeShadowToken(ShadowMapRenderer shadow, Vector3 shadowCenter, float shadowDistance)
    {
        float effectiveDist = MathF.Min(shadowDistance, _renderDistance);
        float maxDistSq = (effectiveDist + 16f) * (effectiveDist + 16f);
        long hash = 0;
        foreach (var list in _chunkProps.Values)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (_removedPropIds.Contains(p.Id)) continue;
                if (Vector3.DistanceSquared(p.Position, shadowCenter) > maxDistSq) continue;
                if (!shadow.IntersectsLightVolume(p.WorldBoundsMin, p.WorldBoundsMax)) continue;
                unchecked
                {
                    long h = p.Id.GetHashCode(StringComparison.Ordinal);
                    h = h * 31 + p.Position.X.GetHashCode();
                    h = h * 31 + p.Position.Y.GetHashCode();
                    h = h * 31 + p.Position.Z.GetHashCode();
                    h = h * 31 + p.WorldBoundsMin.X.GetHashCode();
                    h = h * 31 + p.WorldBoundsMin.Y.GetHashCode();
                    h = h * 31 + p.WorldBoundsMin.Z.GetHashCode();
                    h = h * 31 + p.WorldBoundsMax.X.GetHashCode();
                    h = h * 31 + p.WorldBoundsMax.Y.GetHashCode();
                    h = h * 31 + p.WorldBoundsMax.Z.GetHashCode();
                    hash ^= h;
                }
            }
        }
        return hash;
    }

    public BiomePropManager(
        OctreeChunkStreamer? streamer,
        WorldContentRegistry? contentRegistry,
        BrushRegistry? brushes = null,
        EntityManager? entities = null,
        EngineSettings? settings = null)
    {
        _streamer = streamer;
        _contentRegistry = contentRegistry ?? streamer?.ContentRegistry;
        _brushes = brushes ?? BrushRegistry.FromSettings(settings ?? EngineSettings.Default, _contentRegistry);
        _entities = entities;
        if (settings is not null)
        {
            _enabled = settings.PropsEnabled;
            RenderDistance = settings.PropDistance;
        }
    }

    public bool IsRemoved(string propId)
        => !string.IsNullOrWhiteSpace(propId) && _removedPropIds.Contains(propId.Trim());

    public bool RemoveProp(string propId)
    {
        if (string.IsNullOrWhiteSpace(propId))
            return false;
        if (!_removedPropIds.Add(propId.Trim())) return false;
        ShadowRevision++;
        return true;
    }

    public bool RestoreProp(string propId)
    {
        if (string.IsNullOrWhiteSpace(propId))
            return false;
        string id = propId.Trim();
        if (!_removedPropIds.Contains(id) || _entities?.FindByTag(ConversionTagPrefix + id).Count > 0)
            return false;
        _removedPropIds.Remove(id);
        ShadowRevision++;
        return true;
    }

    public List<string> ExportRemovedPropIds()
        => _removedPropIds.OrderBy(static id => id, StringComparer.OrdinalIgnoreCase).ToList();

    public void RestoreRemovedPropIds(IEnumerable<string>? ids)
    {
        _removedPropIds.Clear();
        ShadowRevision++;
        if (ids is null) return;
        foreach (var id in ids)
        {
            if (!string.IsNullOrWhiteSpace(id))
                _removedPropIds.Add(id.Trim());
        }
    }

    public void InvalidateChunkCache()
    {
        _chunkProps.Clear();
        _ruleIds.Clear();
        _failedModels.Clear();
        _maxHorizontalReach = null;
        _cachedSeed = int.MinValue;
        _cachedEpoch = -1;
        _nextColumn = 0;
        ShadowRevision++;
    }

    /// <summary>
    /// Deterministically generates (or fetches from cache) all props belonging to chunk column (cx, cz).
    /// Untouched props have stable IDs (<c>prop:cx,cz:ruleId:slot</c>) and identical coordinates across sessions.
    /// </summary>
    public IReadOnlyList<BiomePropInstance> GetPropsInChunk(int chunkX, int chunkZ)
    {
        if (_streamer is null || _streamer.StreamBiomeCatalog is null || _streamer.StreamBiomeCatalog.Count == 0)
            return [];

        RefreshScatterCache(_streamer);

        var key = (chunkX, chunkZ);
        if (_chunkProps.TryGetValue(key, out var cached))
            return cached;

        var list = GenerateChunkColumnProps(chunkX, chunkZ);
        _chunkProps[key] = list;
        if (list.Count > 0) ShadowRevision++;
        return list;
    }

    public List<BiomePropInstance> QueryRadius(Vector3 center, float radius, bool includeRemoved = false)
    {
        var results = new List<BiomePropInstance>();
        if (_streamer is null || radius <= 0f || !float.IsFinite(radius) || !IsFinite(center))
            return results;

        float chunkSize = MathF.Max(1f, _streamer.ChunkWorldSize);
        if (!TryGetColumn((double)center.X - radius, chunkSize, out int minCx)
            || !TryGetColumn((double)center.X + radius, chunkSize, out int maxCx)
            || !TryGetColumn((double)center.Z - radius, chunkSize, out int minCz)
            || !TryGetColumn((double)center.Z + radius, chunkSize, out int maxCz))
            return results;

        long width = (long)maxCx - minCx + 1;
        long depth = (long)maxCz - minCz + 1;
        if (width > MaxRadiusQueryColumns || depth > MaxRadiusQueryColumns / width)
            return results;

        float rSq = radius * radius;

        for (int cx = minCx; cx <= maxCx; cx++)
        {
            for (int cz = minCz; cz <= maxCz; cz++)
            {
                var props = GetPropsInChunk(cx, cz);
                for (int i = 0; i < props.Count; i++)
                {
                    var p = props[i];
                    if (!includeRemoved && _removedPropIds.Contains(p.Id))
                        continue;
                    if (Vector3.DistanceSquared(p.Position, center) <= rSq)
                        results.Add(p);
                }
            }
        }
        return results;
    }

    public bool TryRaycast(Vector3 origin, Vector3 direction, float maxDistance, out BiomePropRaycastHit hit)
    {
        hit = default;
        float lengthSquared = direction.LengthSquared();
        if (!_enabled || _streamer?.StreamBiomeCatalog is not { Count: > 0 } catalog
            || maxDistance <= 0f || !float.IsFinite(maxDistance) || !IsFinite(origin)
            || !float.IsFinite(lengthSquared) || lengthSquared < 1e-8f)
            return false;

        var dir = Vector3.Normalize(direction);
        float chunkSize = MathF.Max(1f, _streamer.ChunkWorldSize);
        if (!TryGetColumn(origin.X, chunkSize, out int cx)
            || !TryGetColumn(origin.Z, chunkSize, out int cz)
            || !TryGetColumn(origin.X + (double)dir.X * maxDistance, chunkSize, out int endX)
            || !TryGetColumn(origin.Z + (double)dir.Z * maxDistance, chunkSize, out int endZ))
            return false;

        RefreshScatterCache(_streamer);
        _maxHorizontalReach ??= ComputeMaxHorizontalReach(catalog);
        float reach = MathF.Max(chunkSize, _maxHorizontalReach.Value);
        double padding = Math.Ceiling((double)reach / chunkSize);
        if (Math.Min(cx, endX) - padding <= int.MinValue || Math.Max(cx, endX) + padding >= int.MaxValue
            || Math.Min(cz, endZ) - padding <= int.MinValue || Math.Max(cz, endZ) + padding >= int.MaxValue)
            return false;
        int margin = (int)padding;

        int stepX = Math.Sign(dir.X);
        int stepZ = Math.Sign(dir.Z);
        double nextX = FirstColumnCrossing(origin.X, dir.X, cx, chunkSize);
        double nextZ = FirstColumnCrossing(origin.Z, dir.Z, cz, chunkSize);
        double strideX = chunkSize / Math.Abs((double)dir.X);
        double strideZ = chunkSize / Math.Abs((double)dir.Z);
        float bestT = maxDistance;
        BiomePropInstance? best = null;
        var visited = new HashSet<(int X, int Z)>();

        // Walk the ray in X/Z. Any prop hit in the current segment must belong
        // to the current column or one of its footprint neighbors.
        while (true)
        {
            for (int x = cx - margin; x <= cx + margin; x++)
            {
                for (int z = cz - margin; z <= cz + margin; z++)
                {
                    if (!visited.Add((x, z)))
                        continue;
                    foreach (var prop in GetPropsInChunk(x, z))
                    {
                        if (!_removedPropIds.Contains(prop.Id)
                            && RayIntersectsAabb(origin, dir, prop.WorldBoundsMin, prop.WorldBoundsMax, out float t)
                            && t >= 0f && t < bestT)
                        {
                            bestT = t;
                            best = prop;
                        }
                    }
                }
            }

            double next = Math.Min(nextX, nextZ);
            if (next >= bestT)
                break;
            if (nextX == next)
            {
                cx += stepX;
                nextX += strideX;
            }
            if (nextZ == next)
            {
                cz += stepZ;
                nextZ += strideZ;
            }
        }

        if (best is null)
            return false;

        hit = new BiomePropRaycastHit(best.Value, bestT, origin + (dir * bestT));
        return true;
    }

    private static bool IsFinite(Vector3 value)
        => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool TryGetColumn(double coordinate, float chunkSize, out int column)
    {
        double index = Math.Floor(coordinate / chunkSize);
        // Leave space for inclusive loop increments and neighboring columns.
        if (index > int.MinValue && index < int.MaxValue)
        {
            column = (int)index;
            return true;
        }
        column = 0;
        return false;
    }

    private static double FirstColumnCrossing(float origin, float direction, int column, float chunkSize)
    {
        if (direction == 0f)
            return double.PositiveInfinity;

        double boundary = ((double)column + (direction > 0f ? 1 : 0)) * chunkSize;
        return (boundary - origin) / direction;
    }

    /// <summary>
    /// Converts a procedural prop into a live editable voxel entity at the exact same world transform,
    /// recording the procedural prop's ID in delta persistence so it never duplicates on reload.
    /// </summary>
    public EntityNode? ConvertToEntity(string propId, string? ownerId = null)
    {
        if (_entities is null || string.IsNullOrWhiteSpace(propId))
            return null;

        if (!TryFindPropById(propId.Trim(), out var prop) || _removedPropIds.Contains(prop.Id))
            return null;

        if (ModelAssetCache.IsSupportedModelExtension(prop.ModelPath))
            return null;

        if (!AssetLoader.Exists(prop.ModelPath))
            return null;

        string yaml = AssetLoader.ReadAllText(prop.ModelPath);
        if (string.IsNullOrWhiteSpace(yaml))
            return null;

        float effectiveVoxelScale = prop.VoxelScale * prop.UniformScale;
        var entity = _entities.SpawnFromModelYaml(
            yaml,
            prop.Position,
            prop.YawDeg,
            effectiveVoxelScale,
            enforceConnectivity: true,
            ownerId: ownerId,
            customName: prop.RuleId);

        if (entity is not null)
        {
            // The tag is the recovery journal entry: if the delta file write fails, loading the
            // entity re-records the removal, so the prop can never regenerate under its replacement.
            entity.AddTag(ConversionTagPrefix + prop.Id);
        }

        RemoveProp(prop.Id);
        return entity;
    }

    public bool TryFindPropById(string propId, out BiomePropInstance prop)
    {
        prop = default;
        if (string.IsNullOrWhiteSpace(propId))
            return false;

        // Parse deterministic ID format "prop:<cx>,<cz>:<ruleId>:<slot>"
        if (!propId.StartsWith("prop:", StringComparison.OrdinalIgnoreCase))
            return false;

        var parts = propId.Split(':');
        if (parts.Length < 4)
            return false;
        var coords = parts[1].Split(',');
        if (coords.Length != 2 || !int.TryParse(coords[0], out int cx) || !int.TryParse(coords[1], out int cz))
            return false;

        var list = GetPropsInChunk(cx, cz);
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].Id, propId, StringComparison.OrdinalIgnoreCase))
            {
                prop = list[i];
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Updates nearby chunk-column caches, prunes far columns, and renders visible procedural props
    /// through Opaque → Cutout (double-sided 0.45 cutoff) → Translucent passes using shared GPU prototypes.
    /// </summary>
    public void PrepareFrame(Vector3 center)
    {
        if (!_enabled || _streamer?.StreamBiomeCatalog is not { Count: > 0 })
            return;

        EnsureNearbyColumns(center, _renderDistance);
        PruneDistantColumns(center, _renderDistance + (_streamer.ChunkWorldSize * 3f));
    }

    public void Draw3D(Camera3D camera, float aspect)
    {
        VisiblePropCount = 0;
        LastDrawCalls = 0;

        if (!_enabled || _streamer is null || !Raylib.IsWindowReady())
            return;

        float maxDistSq = _renderDistance * _renderDistance;
        var frustum = ViewFrustum.FromCamera(camera, aspect, 0.1f, _renderDistance + 32f);

        ClearVisibleProps();
        bool hasCutout = false;

        foreach (var list in _chunkProps.Values)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (_removedPropIds.Contains(p.Id))
                    continue;
                if (Vector3.DistanceSquared(p.Position, camera.Position) > maxDistSq)
                    continue;
                if (!frustum.IntersectsAabb(p.WorldBoundsMin, p.WorldBoundsMax))
                    continue;

                var proto = GetOrBuildPrototype(p.ModelPath, ensureGpu: true);
                if (proto is null || proto.GpuMeshes.Count == 0)
                    continue;

                var transform = BuildPropTransform(proto, p);
                AddVisibleTransform(proto, transform);
                VisiblePropCount++;
                if (proto.HasCutout) hasCutout = true;
                if (proto.HasTranslucent) _translucentProps.Add((proto, transform));
            }
        }

        if (VisiblePropCount == 0)
            return;

        bool hasAtlas = _streamer.TryGetAtlasMaterial(out var atlasMaterial);
        int drawCalls = 0;

        void DrawPass(VoxelOpacity targetOpacity)
        {
            if (targetOpacity != VoxelOpacity.Translucent)
            {
                foreach (var proto in _visiblePrototypes)
                {
                    foreach (var entry in proto.GpuMeshes)
                    {
                        if (entry.Opacity != targetOpacity || (entry.UsesAtlas && !hasAtlas)) continue;
                        var material = entry.UsesAtlas ? atlasMaterial : entry.Material;
                        bool canInstance = _streamer.TryGetInstancedMaterial(material, out var instancedMaterial);
                        drawCalls += DrawBatch(entry.Mesh, material, instancedMaterial, canInstance, proto.VisibleTransforms);
                    }
                }
                return;
            }

            foreach (var (proto, transform) in _translucentProps)
            {
                var meshes = proto.GpuMeshes;
                for (int m = 0; m < meshes.Count; m++)
                {
                    var entry = meshes[m];
                    if (entry.Opacity != targetOpacity) continue;
                    if (entry.UsesAtlas)
                    {
                        if (hasAtlas)
                        {
                            Raylib.DrawMesh(entry.Mesh, atlasMaterial, transform);
                            drawCalls++;
                        }
                    }
                    else
                    {
                        Raylib.DrawMesh(entry.Mesh, entry.Material, transform);
                        drawCalls++;
                    }
                }
            }
        }

        // Pass 1: Opaque trunks & boulders
        _streamer.SetPropAlphaCutoff(0.0f);
        DrawPass(VoxelOpacity.Opaque);

        // Pass 2: Cutout leaf canopies (double-sided crisp alpha test)
        if (hasCutout)
        {
            Rlgl.DisableBackfaceCulling();
            _streamer.SetPropAlphaCutoff(0.45f);
            DrawPass(VoxelOpacity.Cutout);
            Rlgl.EnableBackfaceCulling();
        }

        // Pass 3: Translucent prop voxels if any
        if (_translucentProps.Count > 0)
        {
            Rlgl.DisableBackfaceCulling();
            Rlgl.DisableDepthMask();
            _streamer.SetPropAlphaCutoff(0.02f);
            DrawPass(VoxelOpacity.Translucent);
            Rlgl.EnableDepthMask();
            Rlgl.EnableBackfaceCulling();
        }

        _streamer.SetPropAlphaCutoff(0.0f);
        LastDrawCalls = drawCalls;
    }

    /// <summary>
    /// Submits procedural props within <paramref name="shadowDistance"/> into the directional shadow map
    /// using fast depth-only for opaque trunks/boulders and alpha-tested depth for cutout foliage canopies.
    /// </summary>
    public unsafe int DrawShadowPass(ShadowMapRenderer shadowMap, Vector3 shadowCenter, float shadowDistance)
    {
        if (!_enabled || _streamer is null || !Raylib.IsWindowReady())
            return 0;

        float effectiveDist = MathF.Min(shadowDistance, _renderDistance);
        float maxDistSq = (effectiveDist + 16f) * (effectiveDist + 16f);

        ClearVisibleProps();
        bool hasCutout = false;

        foreach (var list in _chunkProps.Values)
        {
            for (int i = 0; i < list.Count; i++)
            {
                var p = list[i];
                if (_removedPropIds.Contains(p.Id))
                    continue;
                if (Vector3.DistanceSquared(p.Position, shadowCenter) > maxDistSq)
                    continue;
                if (!shadowMap.IntersectsLightVolume(p.WorldBoundsMin, p.WorldBoundsMax))
                    continue;

                var proto = GetOrBuildPrototype(p.ModelPath, ensureGpu: true);
                if (proto is null || proto.GpuMeshes.Count == 0)
                    continue;

                AddVisibleTransform(proto, BuildPropTransform(proto, p));
                if (proto.HasCutout) hasCutout = true;
            }
        }

        if (_visiblePrototypes.Count == 0)
            return 0;

        int drawCalls = 0;
        var opaqueMat = shadowMap.OpaqueDepthMaterial;
        shadowMap.SetPropAlphaCutoff(0.0f);

        foreach (var proto in _visiblePrototypes)
        {
            for (int m = 0; m < proto.GpuMeshes.Count; m++)
            {
                if (proto.GpuMeshes[m].Opacity == VoxelOpacity.Opaque)
                {
                    bool canInstance = shadowMap.TryGetInstancedDepthMaterial(opaqueMat, out var instancedMaterial);
                    drawCalls += DrawBatch(proto.GpuMeshes[m].Mesh, opaqueMat, instancedMaterial, canInstance, proto.VisibleTransforms);
                }
            }
        }

        if (hasCutout)
        {
            bool hasAtlas = _streamer.TryGetAtlasMaterial(out var atlasMaterial);
            var atlasTex = (hasAtlas && atlasMaterial.Maps != null)
                ? atlasMaterial.Maps[(int)MaterialMapIndex.Albedo].Texture
                : default;

            Rlgl.DisableBackfaceCulling();
            shadowMap.SetPropAlphaCutoff(0.45f);
            foreach (var proto in _visiblePrototypes)
            {
                if (!proto.HasCutout) continue;
                for (int m = 0; m < proto.GpuMeshes.Count; m++)
                {
                    var entry = proto.GpuMeshes[m];
                    if (entry.Opacity != VoxelOpacity.Cutout) continue;
                    var tex = entry.UsesAtlas
                        ? atlasTex
                        : (entry.Material.Maps != null ? entry.Material.Maps[(int)MaterialMapIndex.Albedo].Texture : default);
                    var cutoutMat = shadowMap.PrepareCutoutDepthMaterial(tex);
                    bool canInstance = shadowMap.TryGetInstancedDepthMaterial(cutoutMat, out var instancedMaterial);
                    drawCalls += DrawBatch(entry.Mesh, cutoutMat, instancedMaterial, canInstance, proto.VisibleTransforms);
                }
            }
            Rlgl.EnableBackfaceCulling();
            shadowMap.SetPropAlphaCutoff(0.0f);
        }

        return drawCalls;
    }

    private void ClearVisibleProps()
    {
        foreach (var prototype in _visiblePrototypes)
            prototype.VisibleTransforms.Clear();
        _visiblePrototypes.Clear();
        _translucentProps.Clear();
    }

    private void AddVisibleTransform(PropPrototype prototype, Matrix4x4 transform)
    {
        if (prototype.VisibleTransforms.Count == 0)
            _visiblePrototypes.Add(prototype);
        prototype.VisibleTransforms.Add(transform);
    }

    private static unsafe int DrawBatch(Mesh mesh, Material material, Material instancedMaterial,
        bool canInstance, List<Matrix4x4> transforms)
    {
        if (canInstance && transforms.Count > 1)
        {
            fixed (Matrix4x4* matrices = CollectionsMarshal.AsSpan(transforms))
                Raylib.DrawMeshInstanced(mesh, instancedMaterial, matrices, transforms.Count);
            return 1;
        }

        foreach (var transform in transforms)
            Raylib.DrawMesh(mesh, material, transform);
        return transforms.Count;
    }

    [LuaBindingGroup("World props")]
    [LuaBinding("World.Props.IsEnabled", "", "boolean", "is enabled.")]
    [LuaBinding("World.Props.SetEnabled", "v:boolean", "void", "set enabled.")]
    [LuaBinding("World.Props.GetRenderDistance", "", "number", "get render distance.")]
    [LuaBinding("World.Props.SetRenderDistance", "d:number", "void", "set render distance.")]
    [LuaBinding("World.Props.GetRemovedCount", "", "integer", "get removed count.")]
    [LuaBinding("World.Props.GetActiveChunkCount", "", "integer", "get active chunk count.")]
    [LuaBinding("World.Props.GetVisibleCount", "", "integer", "get visible count.")]
    [LuaBinding("World.Props.Remove", "propId:string", "boolean", "remove.")]
    [LuaBinding("World.Props.Restore", "arg1:string", "boolean", "restore.")]
    [LuaBinding("World.Props.GetInChunk", "cx:integer;cz:integer", "table[]", "get in chunk.")]
    [LuaBinding("World.Props.QueryRadius", "x:number;y:number;z:number;r:number", "table[]", "query radius.")]
    [LuaBinding("World.Props.Raycast", "ox:number;oy:number;oz:number;dx:number;dy:number;dz:number;maxDist?:number|nil", "any", "raycast.")]
    [LuaBinding("World.Props.ConvertToEntity", "propId:string;ownerId?:string|nil", "any", "convert to entity.")]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);

        lua.RegisterFunction("World.Props.IsEnabled", new Func<bool>(() => Enabled));
        lua.RegisterFunction("World.Props.SetEnabled", new Action<bool>(v => Enabled = v));
        lua.RegisterFunction("World.Props.GetRenderDistance", new Func<double>(() => RenderDistance));
        lua.RegisterFunction("World.Props.SetRenderDistance", new Action<double>(d => RenderDistance = (float)d));
        lua.RegisterFunction("World.Props.GetRemovedCount", new Func<int>(() => RemovedCount));
        lua.RegisterFunction("World.Props.GetActiveChunkCount", new Func<int>(() => CachedChunkColumnCount));
        lua.RegisterFunction("World.Props.GetVisibleCount", new Func<int>(() => VisiblePropCount));
        lua.RegisterFunction("World.Props.Remove", new Func<string, bool>(RemoveProp));
        lua.RegisterFunction("World.Props.Restore", new Func<string, bool>(RestoreProp));

        lua.RegisterFunction("World.Props.GetInChunk", new Func<int, int, DynValue>((cx, cz) =>
            ToLuaPropArray(lua, GetPropsInChunk(cx, cz))));

        lua.RegisterFunction("World.Props.QueryRadius", new Func<double, double, double, double, DynValue>((x, y, z, r) =>
            ToLuaPropArray(lua, QueryRadius(new Vector3((float)x, (float)y, (float)z), (float)r))));

        lua.RegisterFunction("World.Props.Raycast", new Func<double, double, double, double, double, double, double?, DynValue>((ox, oy, oz, dx, dy, dz, maxDist) =>
        {
            if (!TryRaycast(new Vector3((float)ox, (float)oy, (float)oz), new Vector3((float)dx, (float)dy, (float)dz), (float)(maxDist ?? 12.0), out var hit))
                return DynValue.Nil;

            var tbl = ToLuaPropTable(lua, hit.Prop);
            tbl["distance"] = hit.Distance;
            tbl["hitX"] = hit.HitPoint.X;
            tbl["hitY"] = hit.HitPoint.Y;
            tbl["hitZ"] = hit.HitPoint.Z;
            return DynValue.NewTable(tbl);
        }));

        lua.RegisterFunction("World.Props.ConvertToEntity", new Func<string, string?, DynValue>((propId, ownerId) =>
        {
            var ent = ConvertToEntity(propId, ownerId);
            if (ent is null || _entities is null)
                return DynValue.Nil;
            return _entities.TryGet(ent.EntityId, out _)
                ? UserData.Create(new EntityLuaHandle(ent, _entities))
                : DynValue.Nil;
        }));
    }

    private List<BiomePropInstance> GenerateChunkColumnProps(int chunkX, int chunkZ)
    {
        var results = new List<BiomePropInstance>(4);
        if (_streamer is null || _streamer.StreamBiomeCatalog is null)
            return results;

        float chunkSize = MathF.Max(1f, _streamer.ChunkWorldSize);
        float originX = chunkX * chunkSize;
        float originZ = chunkZ * chunkSize;
        int seed = _streamer.StreamWorldSeed;

        string centerBiomeName = _streamer.BiomeProvider.GetBiomeAt(originX + (chunkSize * 0.5f), originZ + (chunkSize * 0.5f));
        if (!_streamer.StreamBiomeCatalog.TryGetValue(centerBiomeName, out var biome) || biome.Props.Count == 0)
            return results;

        var ruleIds = GetRuleIds(biome);
        var placedSpacings = new List<float>(4);
        for (int r = 0; r < biome.Props.Count; r++)
        {
            var rule = biome.Props[r];
            if (ruleIds[r] is not { } ruleId || string.IsNullOrWhiteSpace(rule.Model) || rule.Density <= 0f)
                continue;

            float clampedDensity = Math.Clamp(rule.Density, 0f, 6f);
            int whole = (int)MathF.Floor(clampedDensity);
            float frac = clampedDensity - whole;
            int count = whole + (Hash01(seed, chunkX, chunkZ, r, -1) < frac ? 1 : 0);
            if (count <= 0)
                continue;

            float margin = MathF.Min(2.0f, chunkSize * 0.2f);
            float span = MathF.Max(1f, chunkSize - (margin * 2f));

            for (int slot = 0; slot < count; slot++)
            {
                float u = Hash01(seed, chunkX, chunkZ, r, (slot * 4) + 0);
                float v = Hash01(seed, chunkX, chunkZ, r, (slot * 4) + 1);
                float wx = originX + margin + (u * span);
                float wz = originZ + margin + (v * span);

                string localBiome = _streamer.BiomeProvider.GetBiomeAt(wx, wz);
                if (!string.Equals(localBiome, biome.Name, StringComparison.OrdinalIgnoreCase))
                    continue;

                float surfaceY = _streamer.SampleTerrainHeightAt(wx, wz);
                float evalHeight = biome.RelativeToSeaLevel
                    ? surfaceY - OctreeBiomeTerrainGenerator.SeaLevel
                    : surfaceY;
                if (evalHeight < rule.MinHeight || evalHeight > rule.MaxHeight)
                    continue;

                bool tooClose = false;
                for (int e = 0; e < results.Count; e++)
                {
                    float dx = results[e].Position.X - wx;
                    float dz = results[e].Position.Z - wz;
                    float minSpacing = MathF.Max(rule.MinSpacing, placedSpacings[e]);
                    if ((dx * dx) + (dz * dz) < minSpacing * minSpacing)
                    {
                        tooClose = true;
                        break;
                    }
                }
                if (tooClose)
                    continue;
                if (_streamer.SampleTerrainSlopeAt(wx, wz) > rule.MaxSlope)
                    continue;
                if (_streamer.IsSurfaceCarvedByCave(wx, surfaceY, wz))
                    continue;

                float yawDeg = rule.RandomYaw ? Hash01(seed, chunkX, chunkZ, r, (slot * 4) + 2) * 360f : 0f;
                float scaleT = Hash01(seed, chunkX, chunkZ, r, (slot * 4) + 3);
                float minS = MathF.Max(0.25f, rule.ScaleMin);
                float maxS = GetMaxScale(rule);
                float uniformScale = minS + ((maxS - minS) * scaleT);
                float voxelScale = MathF.Max(0.1f, rule.VoxelScale);

                // Sink slightly into ground so trunks stay cleanly seated on sloped cells
                var pos = new Vector3(wx, surfaceY - 0.15f, wz);

                var proto = GetOrBuildPrototype(rule.Model, ensureGpu: false);
                if (proto is null)
                    continue;
                var (wMin, wMax) = ComputeWorldBounds(proto, pos, voxelScale * uniformScale);

                string id = $"prop:{chunkX},{chunkZ}:{ruleId}:{slot}";
                results.Add(new BiomePropInstance(
                    id,
                    ruleId,
                    rule.Model.Trim(),
                    chunkX,
                    chunkZ,
                    pos,
                    yawDeg,
                    voxelScale,
                    uniformScale,
                    wMin,
                    wMax));
                placedSpacings.Add(rule.MinSpacing);
            }
        }

        return results;
    }

    private string?[] GetRuleIds(BiomeAssetDefinition biome)
    {
        if (_ruleIds.TryGetValue(biome, out var ids))
            return ids;

        ids = new string?[biome.Props.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < ids.Length; i++)
        {
            string? configured = biome.Props[i].Id;
            string id = string.IsNullOrWhiteSpace(configured) ? $"prop_{i}" : configured.Trim();
            if (seen.Add(id))
                ids[i] = id;
            else
                _logger.LogWarning($"Ignoring duplicate biome prop rule '{id}' in '{biome.Name}'.");
        }
        _ruleIds.Add(biome, ids);
        return ids;
    }

    private static float GetMaxScale(BiomePropScatterDefinition rule)
        => MathF.Max(MathF.Max(0.25f, rule.ScaleMin), rule.ScaleMax);

    private float ComputeMaxHorizontalReach(IReadOnlyDictionary<string, BiomeAssetDefinition> catalog)
    {
        float maxReach = 0f;
        foreach (var biome in catalog.Values)
        {
            var ids = GetRuleIds(biome);
            for (int i = 0; i < ids.Length; i++)
            {
                var rule = biome.Props[i];
                if (ids[i] is null || rule.Density <= 0f)
                    continue;
                var prototype = GetOrBuildPrototype(rule.Model, ensureGpu: false);
                if (prototype is not null)
                {
                    float scale = MathF.Max(0.1f, rule.VoxelScale) * GetMaxScale(rule);
                    maxReach = MathF.Max(maxReach, prototype.HorizontalRadius * scale);
                }
            }
        }
        return maxReach;
    }

    private PropPrototype? GetOrBuildPrototype(string modelPath, bool ensureGpu)
    {
        if (string.IsNullOrWhiteSpace(modelPath))
            return null;

        string key = modelPath.Trim();
        if (_prototypes.TryGetValue(key, out var existing))
        {
            if (ensureGpu && !existing.GpuBuilt && (existing.CpuMesh is not null || existing.ModelAsset is not null) && _streamer is not null && Raylib.IsWindowReady())
            {
                UploadPrototypeGpu(existing);
            }
            return existing;
        }

        if (_failedModels.Contains(key))
            return null;

        try
        {
            if (ModelAssetCache.IsSupportedModelExtension(key))
            {
                var modelAsset = ModelAssetCache.Shared.GetOrLoad(key, ensureGpu: ensureGpu && _streamer is not null && Raylib.IsWindowReady())
                    ?? throw new FileNotFoundException("3D model is missing or unreadable from the mounted assets.", key);

                var modelProto = new PropPrototype
                {
                    ModelPath = key,
                    ModelOriginOffset = modelAsset.OriginOffset,
                    LocalMin = modelAsset.OriginOffset + modelAsset.BoundsMin,
                    LocalMax = modelAsset.OriginOffset + modelAsset.BoundsMax,
                    HorizontalRadius = modelAsset.HorizontalRadius,
                    OwnsGpuMeshes = false,
                    ModelAsset = modelAsset,
                };

                if (ensureGpu && _streamer is not null && Raylib.IsWindowReady())
                    UploadPrototypeGpu(modelProto);

                _prototypes[key] = modelProto;
                return modelProto;
            }

            var modelData = VoxelModelLoader.LoadFromAssetsVfs(key)
                ?? throw new FileNotFoundException("Model is missing from the mounted assets.", key);

            var built = VoxelModelLoader.BuildOctree(modelData, _brushes);
            // Match VoxelGridComponent's local-space convention: center X/Z and seat Y on the content floor.
            var span = built.ContentMax - built.ContentMin;
            var originOffset = new Vector3(
                -(built.ContentMin.X + (span.X * 0.5f)),
                -built.ContentMin.Y,
                -(built.ContentMin.Z + (span.Z * 0.5f)));
            var cpuMesh = OctreeChunkStreamer.BuildStandaloneSurface(built.World.Root, built.RootSize, _contentRegistry);

            var proto = new PropPrototype
            {
                ModelPath = key,
                ModelOriginOffset = originOffset,
                LocalMin = originOffset + built.ContentMin,
                LocalMax = originOffset + built.ContentMax,
                HorizontalRadius = new Vector2(span.X, span.Z).Length() * 0.5f,
                CpuMesh = cpuMesh,
            };

            if (ensureGpu && _streamer is not null && Raylib.IsWindowReady())
                UploadPrototypeGpu(proto);

            _prototypes[key] = proto;
            return proto;
        }
        catch (Exception ex)
        {
            _failedModels.Add(key);
            _logger.LogWarning($"Failed to load biome prop model '{key}': {ex.Message}");
            return null;
        }
    }

    private void UploadPrototypeGpu(PropPrototype proto)
    {
        if (_streamer is null || !Raylib.IsWindowReady())
            return;

        if (proto.ModelAsset is not null)
        {
            proto.UnloadGpu();
            Material litMat = _streamer.TryGetVertexColorLitMaterial(out var streamerMat)
                ? streamerMat
                : Raylib.LoadMaterialDefault();

            var reloaded = ModelAssetCache.Shared.GetOrLoad(proto.ModelPath, ensureGpu: true, litShader: litMat.Shader);
            if (reloaded is null || !reloaded.GpuReady)
                return;

            if (reloaded.IsObjFormat)
            {
                for (int i = 0; i < reloaded.ObjSubMeshes.Count; i++)
                {
                    var sm = reloaded.ObjSubMeshes[i];
                    var mat = litMat;
                    if (sm.Texture is { Id: > 0 } tex)
                        Raylib.SetMaterialTexture(ref mat, MaterialMapIndex.Albedo, tex);
                    proto.GpuMeshes.Add(new VoxelDrawMesh(sm.Mesh, mat, UsesAtlas: false, VoxelOpacity.Opaque));
                }
            }
            else if (reloaded.HasRaylibModel)
            {
                unsafe
                {
                    var m = reloaded.RaylibModel;
                    if (m.Meshes is not null)
                    {
                        for (int i = 0; i < m.MeshCount; i++)
                        {
                            int matIdx = m.MeshMaterial is not null ? Math.Clamp(m.MeshMaterial[i], 0, Math.Max(0, m.MaterialCount - 1)) : 0;
                            var mat = (m.Materials is not null && m.MaterialCount > 0) ? m.Materials[matIdx] : litMat;
                            if (litMat.Shader.Id > 0)
                                mat.Shader = litMat.Shader;
                            proto.GpuMeshes.Add(new VoxelDrawMesh(m.Meshes[i], mat, UsesAtlas: false, VoxelOpacity.Opaque));
                        }
                    }
                }
            }

            proto.GpuBuilt = true;
            return;
        }

        if (proto.CpuMesh is null)
            return;

        proto.UnloadGpu();
        var built = _streamer.UploadStandaloneSurface(proto.CpuMesh);
        proto.GpuMeshes.AddRange(built);
        proto.HasCutout = built.Any(static m => m.Opacity == VoxelOpacity.Cutout);
        proto.HasTranslucent = built.Any(static m => m.Opacity == VoxelOpacity.Translucent);
        proto.GpuBuilt = true;
    }

    private void RefreshScatterCache(OctreeChunkStreamer streamer)
    {
        var mount = AssetLoader.MountedFileSystem;
        long materialRevision = streamer.MaterialVertexColorRevision;
        if (!ReferenceEquals(_assetsMount, mount) || _cachedMaterialRevision != materialRevision)
        {
            foreach (var prototype in _prototypes.Values)
                prototype.Dispose();
            _prototypes.Clear();
            _cachedMaterialRevision = materialRevision;
        }

        if (!ReferenceEquals(_assetsMount, mount)
            || _cachedSeed != streamer.StreamWorldSeed || _cachedEpoch != streamer.StreamEpoch)
        {
            InvalidateChunkCache();
            _assetsMount = mount;
            _cachedSeed = streamer.StreamWorldSeed;
            _cachedEpoch = streamer.StreamEpoch;
        }
    }

    private void EnsureNearbyColumns(Vector3 center, float distance)
    {
        if (_streamer is null) return;
        RefreshScatterCache(_streamer);
        float chunkSize = MathF.Max(1f, _streamer.ChunkWorldSize);
        int radiusChunks = Math.Max(1, (int)MathF.Ceiling(distance / chunkSize));
        var focus = ((int)MathF.Floor(center.X / chunkSize), (int)MathF.Floor(center.Z / chunkSize));
        if (_columnRadius != radiusChunks)
        {
            _columnRadius = radiusChunks;
            _columnOffsets.Clear();
            for (int z = -radiusChunks; z <= radiusChunks; z++)
            for (int x = -radiusChunks; x <= radiusChunks; x++)
                _columnOffsets.Add((x, z));
            _columnOffsets.Sort(static (a, b) => ((a.X * a.X) + (a.Z * a.Z)).CompareTo((b.X * b.X) + (b.Z * b.Z)));
            _nextColumn = 0;
        }
        if (_columnFocus != focus)
        {
            _columnFocus = focus;
            _nextColumn = 0;
        }

        int generated = 0;
        while (_nextColumn < _columnOffsets.Count && generated < NewColumnsPerFrame)
        {
            var (x, z) = _columnOffsets[_nextColumn++];
            var key = (_columnFocus.X + x, _columnFocus.Z + z);
            if (_chunkProps.ContainsKey(key)) continue;
            GetPropsInChunk(key.Item1, key.Item2);
            generated++;
        }
    }

    private void PruneDistantColumns(Vector3 center, float pruneDistance)
    {
        if (_streamer is null || _chunkProps.Count <= 64)
            return;

        float chunkSize = MathF.Max(1f, _streamer.ChunkWorldSize);
        int pruneChunks = Math.Max(1, (int)MathF.Ceiling(pruneDistance / chunkSize));
        int centerCx = (int)MathF.Floor(center.X / chunkSize);
        int centerCz = (int)MathF.Floor(center.Z / chunkSize);
        List<(int, int)>? stale = null;

        foreach (var key in _chunkProps.Keys)
        {
            // Chebyshev distance keeps the retained square compatible with EnsureNearbyColumns'
            // generated square, so corner columns are not regenerated every frame.
            if (Math.Max(Math.Abs(key.X - centerCx), Math.Abs(key.Z - centerCz)) <= pruneChunks)
                continue;

            stale ??= [];
            stale.Add(key);
        }

        if (stale is not null)
        {
            foreach (var key in stale)
            {
                if (_chunkProps[key].Count > 0) ShadowRevision++;
                _chunkProps.Remove(key);
            }
        }
    }

    private static Matrix4x4 BuildPropTransform(PropPrototype proto, in BiomePropInstance prop)
    {
        float rad = prop.YawDeg * (MathF.PI / 180f);
        float scale = prop.VoxelScale * prop.UniformScale;
        var srt = Matrix4x4.CreateTranslation(proto.ModelOriginOffset)
                * Matrix4x4.CreateScale(scale)
                * Matrix4x4.CreateRotationY(rad)
                * Matrix4x4.CreateTranslation(prop.Position);
        return Matrix4x4.Transpose(srt);
    }

    private static (Vector3 Min, Vector3 Max) ComputeWorldBounds(PropPrototype proto, Vector3 pos, float scale)
    {
        // Conservative yaw-invariant horizontal bounding cylinder radius.
        float r = proto.HorizontalRadius * scale;
        float minY = pos.Y + (proto.LocalMin.Y * scale);
        float maxY = pos.Y + (proto.LocalMax.Y * scale);
        return (new Vector3(pos.X - r, minY, pos.Z - r), new Vector3(pos.X + r, maxY, pos.Z + r));
    }

    private static float Hash01(int seed, int cx, int cz, int ruleIdx, int salt)
    {
        unchecked
        {
            uint h = 2166136261u;
            h = (h ^ (uint)seed) * 16777619u;
            h = (h ^ (uint)cx) * 16777619u;
            h = (h ^ (uint)cz) * 16777619u;
            h = (h ^ (uint)ruleIdx) * 16777619u;
            h = (h ^ (uint)salt) * 16777619u;
            h ^= h >> 13;
            h *= 0x5bd1e995u;
            h ^= h >> 15;
            return (h & 0x00FFFFFFu) / 16777216.0f;
        }
    }

    private static bool RayIntersectsAabb(Vector3 origin, Vector3 dir, Vector3 min, Vector3 max, out float tHit)
    {
        tHit = 0f;
        float tmin = 0f;
        float tmax = float.PositiveInfinity;

        for (int axis = 0; axis < 3; axis++)
        {
            float o = axis == 0 ? origin.X : (axis == 1 ? origin.Y : origin.Z);
            float d = axis == 0 ? dir.X : (axis == 1 ? dir.Y : dir.Z);
            float mn = axis == 0 ? min.X : (axis == 1 ? min.Y : min.Z);
            float mx = axis == 0 ? max.X : (axis == 1 ? max.Y : max.Z);

            if (MathF.Abs(d) < 1e-8f)
            {
                if (o < mn || o > mx) return false;
            }
            else
            {
                float inv = 1f / d;
                float t1 = (mn - o) * inv;
                float t2 = (mx - o) * inv;
                if (t1 > t2) (t1, t2) = (t2, t1);
                tmin = MathF.Max(tmin, t1);
                tmax = MathF.Min(tmax, t2);
                if (tmin > tmax) return false;
            }
        }

        tHit = tmin;
        return true;
    }

    private DynValue ToLuaPropArray(LuaState lua, IReadOnlyList<BiomePropInstance> list)
    {
        var tbl = lua.CreateTable();
        for (int i = 0; i < list.Count; i++)
            tbl[i + 1] = ToLuaPropTable(lua, list[i]);
        return DynValue.NewTable(tbl);
    }

    private Table ToLuaPropTable(LuaState lua, in BiomePropInstance p)
    {
        var t = lua.CreateTable();
        t["id"] = p.Id;
        t["ruleId"] = p.RuleId;
        t["model"] = p.ModelPath;
        t["chunkX"] = p.ChunkX;
        t["chunkZ"] = p.ChunkZ;
        t["x"] = p.Position.X;
        t["y"] = p.Position.Y;
        t["z"] = p.Position.Z;
        t["yaw"] = p.YawDeg;
        t["voxelScale"] = p.VoxelScale;
        t["scale"] = p.UniformScale;
        t["removed"] = _removedPropIds.Contains(p.Id);
        return t;
    }

    public void Dispose()
    {
        foreach (var proto in _prototypes.Values)
            proto.Dispose();
        _prototypes.Clear();
        _chunkProps.Clear();
    }
}
