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
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using Raylib_cs;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.Materials;

namespace LunarRay.Core.Entities;

public readonly record struct VoxelGridCell(int X, int Y, int Z);

public readonly record struct VoxelGridRaycastHit(
    Vector3 WorldHitPoint,
    Vector3 WorldNormal,
    float Distance,
    OctreeFace LocalFace,
    VoxelGridCell HitCell,
    VoxelGridCell AdjacentCell);

public readonly record struct GridConnectivityPruneResult(
    bool DestroyWholeGrid,
    IReadOnlyList<VoxelGridCell> PrunedCells);

/// <summary>
/// Local EditableOctreeWorld backing voxel-authored prefabs (AssetStudio models) and
/// buildable grids attached to an EntityNode.
/// Supports local-space octree raycasting, shared TerrainTextureAtlas GPU rendering,
/// direct voxel placement/removal, and next-tick 6-neighbor structural connectivity pruning.
/// Note: Structural connectivity is intentionally evaluated at integer base-cell resolution
/// (1x1x1 grid cells in local voxel space), even when individual cells contain subdivided detail.
/// </summary>
public sealed class VoxelGridComponent : IDisposable
{
    private static readonly VoxelGridCell[] SixNeighbors =
    [
        new(1, 0, 0), new(-1, 0, 0),
        new(0, 1, 0), new(0, -1, 0),
        new(0, 0, 1), new(0, 0, -1),
    ];

    private readonly HashSet<VoxelGridCell> _occupiedCells = [];
    private readonly List<VoxelDrawMesh> _gpuMeshes = [];
    private SharedPrefabMesh? _sharedPrefab;
    private SharedPrefabMesh.Lease? _sharedMesh;
    private IReadOnlyList<VoxelDrawMesh> Meshes => _sharedMesh?.Meshes ?? _gpuMeshes;
    private bool _meshDirty = true;
    private long _builtMaterialRevision = -1;
    private float? _renderDeformation;

    public EditableOctreeWorld World { get; }
    public int RootSize { get; }
    public int BaseDepth { get; }
    public float VoxelScale { get; }
    public Vector3 ModelOriginOffset { get; }
    public bool EnforceConnectivity { get; set; }
    public VoxelGridCell AnchorCell { get; set; }

    public Vector3 ContentMinVoxel { get; private set; }
    public Vector3 ContentMaxVoxel { get; private set; }
    public bool IsMeshDirty
    {
        get => _meshDirty;
        set
        {
            if (value)
            {
                _renderDeformation = null;
                MarkMeshDirty();
            }
            else
                _meshDirty = false;
        }
    }
    public long MeshRevision { get; private set; }
    public bool IsConnectivityDirty { get; private set; }
    public int OccupiedCellCount => _occupiedCells.Count;

    public VoxelGridComponent(
        EditableOctreeWorld world,
        int rootSize,
        int baseDepth,
        float voxelScale,
        Vector3 modelOriginOffset,
        VoxelGridCell anchorCell,
        bool enforceConnectivity,
        Vector3 contentMinVoxel,
        Vector3 contentMaxVoxel,
        IEnumerable<VoxelGridCell>? occupiedCells = null)
    {
        World = world ?? throw new ArgumentNullException(nameof(world));
        RootSize = Math.Max(1, rootSize);
        BaseDepth = Math.Max(0, baseDepth);
        VoxelScale = MathF.Max(0.01f, voxelScale);
        ModelOriginOffset = modelOriginOffset;
        AnchorCell = anchorCell;
        EnforceConnectivity = enforceConnectivity;
        ContentMinVoxel = contentMinVoxel;
        ContentMaxVoxel = contentMaxVoxel;

        if (occupiedCells is not null)
        {
            foreach (var c in occupiedCells)
                _occupiedCells.Add(c);
        }
        else
        {
            RebuildOccupiedCellsFromOctree();
        }
    }

    public static VoxelGridComponent CreateFromBuiltOctree(
        BuiltVoxelOctree built,
        float voxelScale,
        bool enforceConnectivity,
        VoxelGridCell? explicitAnchor = null)
    {
        var span = built.ContentMax - built.ContentMin;
        var originOffset = new Vector3(
            -(built.ContentMin.X + (span.X * 0.5f)),
            -built.ContentMin.Y,
            -(built.ContentMin.Z + (span.Z * 0.5f)));

        var anchor = explicitAnchor ?? new VoxelGridCell(
            Math.Clamp((int)MathF.Floor(built.ContentMin.X + (span.X * 0.5f)), 0, built.RootSize - 1),
            Math.Clamp((int)MathF.Floor(built.ContentMin.Y), 0, built.RootSize - 1),
            Math.Clamp((int)MathF.Floor(built.ContentMin.Z + (span.Z * 0.5f)), 0, built.RootSize - 1));

        var comp = new VoxelGridComponent(
            built.World,
            built.RootSize,
            built.BaseDepth,
            voxelScale,
            originOffset,
            anchor,
            enforceConnectivity,
            built.ContentMin,
            built.ContentMax);

        // If the geometric center cell happens to be empty, snap anchor to the lowest/first occupied cell
        if (explicitAnchor is null && !comp.HasCell(anchor) && comp._occupiedCells.Count > 0)
        {
            comp.AnchorCell = comp._occupiedCells
                .OrderBy(static c => c.Y)
                .ThenBy(static c => c.X)
                .ThenBy(static c => c.Z)
                .First();
        }

        return comp;
    }

    public static VoxelGridComponent CreateBuildableGrid(
        BrushSpec rootBrush,
        int gridRootSize = 16,
        float voxelScale = 1.0f,
        bool enforceConnectivity = true)
    {
        int rootSize = VoxelModelLoader.NextPowerOfTwo(Math.Clamp(gridRootSize, 2, 64));
        int baseDepth = BitOperations.Log2((uint)rootSize);
        int mid = rootSize / 2;
        var anchor = new VoxelGridCell(mid, 0, mid);

        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        VoxelModelLoader.SetVoxelAtDepth(world.Root, rootSize, baseDepth, anchor.X + 0.5f, anchor.Y + 0.5f, anchor.Z + 0.5f, rootBrush);

        var originOffset = new Vector3(-(anchor.X + 0.5f), -anchor.Y, -(anchor.Z + 0.5f));
        return new VoxelGridComponent(
            world,
            rootSize,
            baseDepth,
            voxelScale,
            originOffset,
            anchor,
            enforceConnectivity,
            new Vector3(anchor.X, anchor.Y, anchor.Z),
            new Vector3(anchor.X + 1, anchor.Y + 1, anchor.Z + 1),
            [anchor]);
    }

    public bool IsInBounds(VoxelGridCell cell)
        => cell.X >= 0 && cell.X < RootSize
        && cell.Y >= 0 && cell.Y < RootSize
        && cell.Z >= 0 && cell.Z < RootSize;

    public bool HasCell(VoxelGridCell cell) => _occupiedCells.Contains(cell);

    public (Vector3 LocalSize, Vector3 LocalOffset) ComputeEntityLocalBounds()
    {
        var min = (ContentMinVoxel + ModelOriginOffset) * VoxelScale;
        var max = (ContentMaxVoxel + ModelOriginOffset) * VoxelScale;
        var size = Vector3.Max(new Vector3(0.05f), max - min);
        var offset = (min + max) * 0.5f;
        return (size, offset);
    }

    internal (Vector3 Min, Vector3 Max) GetRenderBounds(Vector3 position, float yawDeg, Vector3 scale)
    {
        float pad = _renderDeformation ??= MeasureDeformation(World.Root, RootSize);
        var rotation = Matrix4x4.CreateRotationY(yawDeg * (MathF.PI / 180f));
        var center = ((ContentMinVoxel + ContentMaxVoxel) * 0.5f + ModelOriginOffset) * (scale * VoxelScale);
        var extent = ((ContentMaxVoxel - ContentMinVoxel) * 0.5f + new Vector3(pad)) * Vector3.Abs(scale * VoxelScale);
        var worldCenter = position + Vector3.TransformNormal(center, rotation);
        var worldExtent = new Vector3(
            (extent.X * MathF.Abs(rotation.M11)) + (extent.Z * MathF.Abs(rotation.M31)),
            extent.Y,
            (extent.X * MathF.Abs(rotation.M13)) + (extent.Z * MathF.Abs(rotation.M33)));
        return (worldCenter - worldExtent, worldCenter + worldExtent);
    }

    private static float MeasureDeformation(EditableOctreeNode node, float size)
    {
        float pad = 0f;
        if (node.IsInternal)
        {
            for (byte i = 0; i < 8; i++)
                pad = MathF.Max(pad, MeasureDeformation(node.GetChildOrThrow(i), size * 0.5f));
            return pad;
        }
        if (!node.HasAnyGeometryDeformation) return 0f;

        float maxFace = 0f;
        for (int i = 0; i < 6; i++)
            maxFace = MathF.Max(maxFace, MathF.Abs(node.GetFaceOffset((OctreeFace)i)));
        for (int i = 0; i < 8; i++)
        {
            var p = Vector3.Abs(node.GetCornerDisplacement((OctreeCorner)i));
            pad = MathF.Max(pad, MathF.Max(p.X, MathF.Max(p.Y, p.Z)));
        }
        return (pad + maxFace) * size;
    }

    private void MarkMeshDirty()
    {
        _meshDirty = true;
        MeshRevision++;
        _sharedPrefab = null;
    }

    internal void UseSharedPrefabMesh(SharedPrefabMesh sharedMesh) => _sharedPrefab = sharedMesh;

    internal sealed class SharedPrefabMesh
    {
        private readonly Dictionary<(OctreeChunkStreamer, WorldContentRegistry?, long), Lease> _leases = [];

        internal Lease Acquire(VoxelGridComponent grid, OctreeChunkStreamer streamer, WorldContentRegistry? registry,
            long materialRevision)
        {
            var key = (streamer, registry, materialRevision);
            if (!_leases.TryGetValue(key, out var lease))
            {
                lease = new Lease(this, key, streamer.UploadStandaloneSurface(grid.BuildCpuMesh(registry)));
                _leases.Add(key, lease);
            }
            lease.Users++;
            return lease;
        }

        internal sealed class Lease(SharedPrefabMesh owner, (OctreeChunkStreamer, WorldContentRegistry?, long) key,
            IReadOnlyList<VoxelDrawMesh> meshes)
        {
            public IReadOnlyList<VoxelDrawMesh> Meshes { get; } = meshes;
            public int Users { get; set; }

            public void Release()
            {
                if (--Users != 0) return;
                owner._leases.Remove(key);
                UnloadMeshes(Meshes);
            }
        }
    }

    /// <summary>
    /// Converts a grid integer cell's bottom-center into entity-local coordinates (for child device placement).
    /// </summary>
    public Vector3 CellToEntityLocalBaseCenter(VoxelGridCell cell)
    {
        return new Vector3(
            (cell.X + 0.5f + ModelOriginOffset.X) * VoxelScale,
            (cell.Y + ModelOriginOffset.Y) * VoxelScale,
            (cell.Z + 0.5f + ModelOriginOffset.Z) * VoxelScale);
    }

    public bool PlaceVoxel(VoxelGridCell cell, BrushSpec brush)
    {
        if (!IsInBounds(cell) || brush is null)
            return false;

        VoxelModelLoader.SetVoxelAtDepth(World.Root, RootSize, BaseDepth, cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f, brush);
        _occupiedCells.Add(cell);
        RecomputeContentBounds();
        MarkMeshDirty();

        // If a cell is placed without an occupied 6-neighbor (and isn't the anchor), schedule next-tick
        // connectivity validation so disconnected placements cannot survive indefinitely while still
        // allowing multi-voxel batch builds completed within the same tick.
        if (EnforceConnectivity && cell != AnchorCell && !HasAnyOccupiedNeighbor(cell))
            IsConnectivityDirty = true;

        return true;
    }

    private bool HasAnyOccupiedNeighbor(VoxelGridCell cell)
    {
        for (int i = 0; i < SixNeighbors.Length; i++)
        {
            var n = new VoxelGridCell(cell.X + SixNeighbors[i].X, cell.Y + SixNeighbors[i].Y, cell.Z + SixNeighbors[i].Z);
            if (_occupiedCells.Contains(n))
                return true;
        }
        return false;
    }

    public bool RemoveVoxel(VoxelGridCell cell)
    {
        if (!IsInBounds(cell) || !_occupiedCells.Remove(cell))
            return false;

        VoxelModelLoader.SetVoxelAtDepth(World.Root, RootSize, BaseDepth, cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f, null);
        VoxelModelLoader.CollapseUniformSubtrees(World.Root);
        RecomputeContentBounds();
        MarkMeshDirty();

        if (EnforceConnectivity)
            IsConnectivityDirty = true;

        return true;
    }

    /// <summary>
    /// Runs next-tick 6-neighbor BFS from AnchorCell when voxels were removed.
    /// Destroying the anchor cell destroys the entire grid; otherwise any disconnected cells are removed.
    /// </summary>
    public GridConnectivityPruneResult EvaluateConnectivityPrune()
    {
        if (!EnforceConnectivity || !IsConnectivityDirty)
            return new GridConnectivityPruneResult(false, []);

        IsConnectivityDirty = false;

        if (!_occupiedCells.Contains(AnchorCell))
            return new GridConnectivityPruneResult(true, _occupiedCells.ToArray());

        var visited = new HashSet<VoxelGridCell>(_occupiedCells.Count);
        var queue = new Queue<VoxelGridCell>();
        visited.Add(AnchorCell);
        queue.Enqueue(AnchorCell);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            for (int i = 0; i < SixNeighbors.Length; i++)
            {
                var n = new VoxelGridCell(cur.X + SixNeighbors[i].X, cur.Y + SixNeighbors[i].Y, cur.Z + SixNeighbors[i].Z);
                if (_occupiedCells.Contains(n) && visited.Add(n))
                    queue.Enqueue(n);
            }
        }

        if (visited.Count == _occupiedCells.Count)
            return new GridConnectivityPruneResult(false, []);

        var pruned = new List<VoxelGridCell>(_occupiedCells.Count - visited.Count);
        foreach (var cell in _occupiedCells)
        {
            if (!visited.Contains(cell))
                pruned.Add(cell);
        }

        for (int i = 0; i < pruned.Count; i++)
        {
            var cell = pruned[i];
            _occupiedCells.Remove(cell);
            VoxelModelLoader.SetVoxelAtDepth(World.Root, RootSize, BaseDepth, cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f, null);
        }

        VoxelModelLoader.CollapseUniformSubtrees(World.Root);
        RecomputeContentBounds();
        MarkMeshDirty();
        return new GridConnectivityPruneResult(false, pruned);
    }

    public bool TryRaycastLocal(
        Vector3 entityPosition,
        float entityYawDeg,
        Vector3 worldRayOrigin,
        Vector3 worldRayDirection,
        float maxWorldDistance,
        out VoxelGridRaycastHit hit)
    {
        hit = default;
        if (maxWorldDistance <= 0f || worldRayDirection.LengthSquared() < 1e-10f)
            return false;

        var worldDir = Vector3.Normalize(worldRayDirection);
        float rad = entityYawDeg * (MathF.PI / 180f);
        float c = MathF.Cos(rad);
        float s = MathF.Sin(rad);

        // Inverse transform from world space into octree [0..RootSize] local space.
        // Forward Y-rotation: rx = x*c + z*s, rz = -x*s + z*c
        // Inverse Y-rotation: lx = rx*c - rz*s, lz = rx*s + rz*c
        var relOrigin = worldRayOrigin - entityPosition;
        var invOrigin = new Vector3(
            (relOrigin.X * c) - (relOrigin.Z * s),
            relOrigin.Y,
            (relOrigin.X * s) + (relOrigin.Z * c));
        var invDir = new Vector3(
            (worldDir.X * c) - (worldDir.Z * s),
            worldDir.Y,
            (worldDir.X * s) + (worldDir.Z * c));

        var octreeOrigin = (invOrigin / VoxelScale) - ModelOriginOffset;
        float octreeMaxDist = maxWorldDistance / VoxelScale;

        if (!OctreeRaycaster.TryRaycastOctree(
                World.Root,
                default,
                Vector3.Zero,
                RootSize,
                octreeOrigin,
                invDir,
                octreeMaxDist,
                out var octHit))
        {
            return false;
        }

        var localNormal = OctreeRaycaster.GetFaceNormal(octHit.Face);
        var worldNormal = new Vector3(
            (localNormal.X * c) + (localNormal.Z * s),
            localNormal.Y,
            (-localNormal.X * s) + (localNormal.Z * c));

        var shiftedHit = (octHit.HitPoint + ModelOriginOffset) * VoxelScale;
        var worldHitPoint = new Vector3(
            entityPosition.X + (shiftedHit.X * c) + (shiftedHit.Z * s),
            entityPosition.Y + shiftedHit.Y,
            entityPosition.Z + (-shiftedHit.X * s) + (shiftedHit.Z * c));

        // Derive the exact hit voxel cell from the surface hit point nudged slightly inward along the face normal,
        // clamped inside the hit leaf's nominal [LeafMin, LeafMin + LeafSize) bounds so protruding deformed
        // geometry resolves to its owning voxel while collapsed undeformed leaves still report the hit cell.
        var inwardPoint = octHit.HitPoint - (localNormal * MathF.Min(0.01f, octHit.LeafSize * 0.25f));
        float leafEps = MathF.Min(1e-4f, octHit.LeafSize * 0.25f);
        var leafMax = octHit.LeafMin + new Vector3(MathF.Max(0f, octHit.LeafSize - leafEps));
        var clampedPoint = Vector3.Clamp(inwardPoint, octHit.LeafMin, leafMax);
        var hitCell = new VoxelGridCell(
            Math.Clamp((int)MathF.Floor(clampedPoint.X), 0, RootSize - 1),
            Math.Clamp((int)MathF.Floor(clampedPoint.Y), 0, RootSize - 1),
            Math.Clamp((int)MathF.Floor(clampedPoint.Z), 0, RootSize - 1));
        var adjacentCell = new VoxelGridCell(
            hitCell.X + (int)MathF.Round(localNormal.X),
            hitCell.Y + (int)MathF.Round(localNormal.Y),
            hitCell.Z + (int)MathF.Round(localNormal.Z));

        hit = new VoxelGridRaycastHit(
            worldHitPoint,
            Vector3.Normalize(worldNormal),
            octHit.Distance * VoxelScale,
            octHit.Face,
            hitCell,
            adjacentCell);
        return true;
    }

    public SurfaceMesh BuildCpuMesh(WorldContentRegistry? contentRegistry)
        => OctreeChunkStreamer.BuildStandaloneSurface(World.Root, RootSize, contentRegistry);

    public void EnsureGpuMeshes(OctreeChunkStreamer? streamer, WorldContentRegistry? contentRegistry)
    {
        long materialRevision = streamer?.MaterialVertexColorRevision ?? 0;
        if (!IsMeshDirty && _builtMaterialRevision == materialRevision)
            return;

        if (streamer is null || !Raylib.IsWindowReady())
            return;

        ReleaseGpuMeshes();
        if (_sharedPrefab is not null)
            _sharedMesh = _sharedPrefab.Acquire(this, streamer, contentRegistry, materialRevision);
        else
            _gpuMeshes.AddRange(streamer.UploadStandaloneSurface(BuildCpuMesh(contentRegistry)));
        _builtMaterialRevision = materialRevision;
        IsMeshDirty = false;
    }

    public int Draw3D(OctreeChunkStreamer? streamer, WorldContentRegistry? contentRegistry, Vector3 position, float yawDeg, Vector3 scale)
    {
        if (streamer is null || !Raylib.IsWindowReady())
            return 0;

        EnsureGpuMeshes(streamer, contentRegistry);
        var meshes = Meshes;
        if (meshes.Count == 0)
            return 0;

        float rad = yawDeg * (MathF.PI / 180f);
        var srt = Matrix4x4.CreateTranslation(ModelOriginOffset)
                * Matrix4x4.CreateScale(scale * VoxelScale)
                * Matrix4x4.CreateRotationY(rad)
                * Matrix4x4.CreateTranslation(position);
        var transform = Matrix4x4.Transpose(srt);

        bool hasAtlas = streamer.TryGetAtlasMaterial(out var atlasMaterial);
        int drawCalls = 0;

        void DrawPass(VoxelOpacity targetOpacity)
        {
            for (int i = 0; i < meshes.Count; i++)
            {
                var entry = meshes[i];
                if (entry.Opacity != targetOpacity)
                    continue;
                if (entry.UsesAtlas)
                {
                    if (hasAtlas)
                    {
                        streamer.BindAtlasChannels();
                        Raylib.DrawMesh(entry.Mesh, atlasMaterial, transform);
                        drawCalls++;
                    }
                }
                else
                {
                    // Bind channel state per material: DrawMesh does not set this
                    // shader's normal/specular/emissive mode uniforms, so faces
                    // without overrides would inherit the previous draw's channels.
                    var material = entry.Material;
                    MaterialChannelBinder.Bind(ref material);
                    Raylib.DrawMesh(entry.Mesh, material, transform);
                    drawCalls++;
                }
            }
        }

        // Pass 1: Opaque solid voxels
        streamer.SetTerrainAlphaCutoff(0.0f);
        DrawPass(VoxelOpacity.Opaque);

        // Pass 2: Cutout voxels (leaves, grates, lattice fences) — double-sided crisp alpha test
        bool hasCutout = false;
        bool hasTranslucent = false;
        for (int i = 0; i < meshes.Count; i++)
        {
            if (meshes[i].Opacity == VoxelOpacity.Cutout) hasCutout = true;
            else if (meshes[i].Opacity == VoxelOpacity.Translucent) hasTranslucent = true;
        }

        if (hasCutout)
        {
            Rlgl.DisableBackfaceCulling();
            streamer.SetTerrainAlphaCutoff(0.45f);
            DrawPass(VoxelOpacity.Cutout);
            Rlgl.EnableBackfaceCulling();
        }

        // Pass 3: Translucent voxels (glass, liquids)
        if (hasTranslucent)
        {
            Rlgl.DisableBackfaceCulling();
            Rlgl.DisableDepthMask();
            streamer.SetTerrainAlphaCutoff(0.02f);
            DrawPass(VoxelOpacity.Translucent);
            Rlgl.EnableDepthMask();
            Rlgl.EnableBackfaceCulling();
        }

        streamer.SetTerrainAlphaCutoff(0.0f);
        return drawCalls;
    }

    public unsafe int DrawShadowDepth(
        OctreeChunkStreamer? streamer,
        WorldContentRegistry? contentRegistry,
        ShadowMapRenderer shadowMap,
        Vector3 position,
        float yawDeg,
        Vector3 scale)
    {
        if (streamer is null || !Raylib.IsWindowReady())
            return 0;

        EnsureGpuMeshes(streamer, contentRegistry);
        var meshes = Meshes;
        if (meshes.Count == 0)
            return 0;

        float rad = yawDeg * (MathF.PI / 180f);
        var srt = Matrix4x4.CreateTranslation(ModelOriginOffset)
                * Matrix4x4.CreateScale(scale * VoxelScale)
                * Matrix4x4.CreateRotationY(rad)
                * Matrix4x4.CreateTranslation(position);
        var transform = Matrix4x4.Transpose(srt);

        var opaqueMat = shadowMap.OpaqueDepthMaterial;
        bool hasCutout = false;
        int drawCalls = 0;
        shadowMap.SetAlphaCutoff(0.0f);
        for (int i = 0; i < meshes.Count; i++)
        {
            var entry = meshes[i];
            if (entry.Opacity == VoxelOpacity.Opaque)
            {
                Raylib.DrawMesh(entry.Mesh, opaqueMat, transform);
                drawCalls++;
            }
            else if (entry.Opacity == VoxelOpacity.Cutout)
                hasCutout = true;
        }

        if (hasCutout)
        {
            bool hasAtlas = streamer.TryGetAtlasMaterial(out var atlasMaterial);
            var atlasTex = (hasAtlas && atlasMaterial.Maps != null)
                ? atlasMaterial.Maps[(int)MaterialMapIndex.Albedo].Texture
                : default;

            Rlgl.DisableBackfaceCulling();
            shadowMap.SetAlphaCutoff(0.45f);
            for (int i = 0; i < meshes.Count; i++)
            {
                var entry = meshes[i];
                if (entry.Opacity != VoxelOpacity.Cutout)
                    continue;

                var tex = entry.UsesAtlas
                    ? atlasTex
                    : (entry.Material.Maps != null ? entry.Material.Maps[(int)MaterialMapIndex.Albedo].Texture : default);
                var cutoutMat = shadowMap.PrepareCutoutDepthMaterial(tex);
                Raylib.DrawMesh(entry.Mesh, cutoutMat, transform);
                drawCalls++;
            }
            Rlgl.EnableBackfaceCulling();
            shadowMap.SetAlphaCutoff(0.0f);
        }
        return drawCalls;
    }

    public void UnloadGpuMeshes()
    {
        ReleaseGpuMeshes();
        _meshDirty = true;
        MeshRevision++;
    }

    private void ReleaseGpuMeshes()
    {
        _sharedMesh?.Release();
        _sharedMesh = null;
        UnloadMeshes(_gpuMeshes);
        _gpuMeshes.Clear();
    }

    private static void UnloadMeshes(IReadOnlyList<VoxelDrawMesh> meshes)
    {
        if (meshes.Count == 0) return;
        if (Raylib.IsWindowReady())
        {
            for (int i = 0; i < meshes.Count; i++)
                meshes[i].Dispose();
        }
    }

    public void Dispose()
    {
        ReleaseGpuMeshes();
    }

    private void RebuildOccupiedCellsFromOctree()
    {
        _occupiedCells.Clear();
        CollectOccupied(World.Root, Vector3.Zero, RootSize);
        RecomputeContentBounds();

        void CollectOccupied(EditableOctreeNode node, Vector3 min, float size)
        {
            if (node.IsInternal)
            {
                float half = size * 0.5f;
                for (byte i = 0; i < 8; i++)
                {
                    var childMin = min + new Vector3(
                        (i & 1) != 0 ? half : 0f,
                        (i & 2) != 0 ? half : 0f,
                        (i & 4) != 0 ? half : 0f);
                    CollectOccupied(node.GetChildOrThrow(i), childMin, half);
                }
                return;
            }

            if (node.LeafState != OctreeCellState.Solid)
                return;

            int x0 = Math.Clamp((int)MathF.Floor(min.X), 0, RootSize - 1);
            int y0 = Math.Clamp((int)MathF.Floor(min.Y), 0, RootSize - 1);
            int z0 = Math.Clamp((int)MathF.Floor(min.Z), 0, RootSize - 1);
            int x1 = Math.Clamp((int)MathF.Ceiling(min.X + size) - 1, x0, RootSize - 1);
            int y1 = Math.Clamp((int)MathF.Ceiling(min.Y + size) - 1, y0, RootSize - 1);
            int z1 = Math.Clamp((int)MathF.Ceiling(min.Z + size) - 1, z0, RootSize - 1);

            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                        _occupiedCells.Add(new VoxelGridCell(x, y, z));
        }
    }

    private void RecomputeContentBounds()
    {
        _renderDeformation = null;

        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        bool anySolid = false;

        CollectBounds(World.Root, Vector3.Zero, RootSize);

        if (!anySolid)
        {
            ContentMinVoxel = Vector3.Zero;
            ContentMaxVoxel = Vector3.One;
            return;
        }

        ContentMinVoxel = min;
        ContentMaxVoxel = max;

        void CollectBounds(EditableOctreeNode node, Vector3 leafMin, float leafSize)
        {
            if (node.IsInternal)
            {
                float half = leafSize * 0.5f;
                for (byte i = 0; i < 8; i++)
                {
                    var childMin = leafMin + new Vector3(
                        (i & 1) != 0 ? half : 0f,
                        (i & 2) != 0 ? half : 0f,
                        (i & 4) != 0 ? half : 0f);
                    CollectBounds(node.GetChildOrThrow(i), childMin, half);
                }
                return;
            }

            if (node.LeafState != OctreeCellState.Solid)
                return;

            anySolid = true;
            if (!node.HasAnyGeometryDeformation)
            {
                min = Vector3.Min(min, leafMin);
                max = Vector3.Max(max, leafMin + new Vector3(leafSize));
                return;
            }

            for (int i = 0; i < 8; i++)
            {
                var corner = OctreeCellGeometry.Corner(node, leafMin, leafSize, (OctreeCorner)i);
                min = Vector3.Min(min, corner);
                max = Vector3.Max(max, corner);
            }
        }
    }
}
