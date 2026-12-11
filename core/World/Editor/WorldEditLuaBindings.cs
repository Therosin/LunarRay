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
using LunarRay.Core.World.Streaming;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Core.World.Editor;

/// <summary>
/// Game-agnostic <c>World.Edit.*</c> Lua surface over <see cref="IWorldEditHost"/>. It exposes
/// the existing octree edit primitives, selection mathematics and history without encoding any
/// editor tool rules, input handling or UI. Hosts that run as a remote multiplayer client are
/// read-only here: mutations must go through the authoritative <c>Net.EditTerrainOp</c> endpoint.
/// </summary>
public sealed class WorldEditLuaBindings
{
    private readonly Func<IWorldEditHost?> _hostProvider;
    private readonly Func<bool> _isRemoteClient;
    private readonly Func<float> _reachProvider;
    private readonly Func<int> _defaultDepthProvider;
    private bool _disabled;

    public WorldEditLuaBindings(
        Func<IWorldEditHost?> hostProvider,
        Func<bool> isRemoteClient,
        Func<float> reachProvider,
        Func<int> defaultDepthProvider)
    {
        _hostProvider = hostProvider ?? throw new ArgumentNullException(nameof(hostProvider));
        _isRemoteClient = isRemoteClient ?? throw new ArgumentNullException(nameof(isRemoteClient));
        _reachProvider = reachProvider ?? throw new ArgumentNullException(nameof(reachProvider));
        _defaultDepthProvider = defaultDepthProvider ?? throw new ArgumentNullException(nameof(defaultDepthProvider));
    }

    private IWorldEditHost? Host => _disabled ? null : _hostProvider();

    private bool CanMutate => Host is not null && !_isRemoteClient();

    /// <summary>Detaches the bindings from a disposed world so stale Lua closures cannot edit it.</summary>
    public void Disable()
    {
        _disabled = true;
    }

    [LuaBindingGroup("World editing")]
    [LuaBinding("World.Edit.IsAvailable", "", "boolean", "True when the active world exposes terrain editing primitives.")]
    [LuaBinding("World.Edit.IsLocalAuthority", "", "boolean", "True when local edits are authoritative (singleplayer or host); false on remote clients.")]
    [LuaBinding("World.Edit.GetReach", "", "number", "Configured editor raycast reach in world units.")]
    [LuaBinding("World.Edit.GetDefaultGridDepth", "", "integer", "Configured initial edit grid depth.")]
    [LuaBinding("World.Edit.GetGridDepthRange", "", "table", "Grid depth limits: { min, max }.")]
    [LuaBinding("World.Edit.GetGridSize", "depth:integer", "number", "Cell size in world units at an octree depth.")]
    [LuaBinding("World.Edit.GetChunkWorldSize", "", "number", "World size of one streamed chunk.")]
    [LuaBinding("World.Edit.GetSculptStep", "", "number", "Engine face/corner sculpt step.")]
    [LuaBinding("World.Edit.GetHistory", "", "table", "Undo/redo counts: { undo, redo }.")]
    [LuaBinding("World.Edit.Select", "hit:table;depth:integer", "table|nil", "Resolve the grid selection at depth for a terrain raycast hit.")]
    [LuaBinding("World.Edit.Inspect", "hit:table", "table|nil", "Layers at a terrain hit: { block, resource, cover, effect }.")]
    [LuaBinding("World.Edit.Carve", "hit:table;depth:integer", "boolean", "Remove the selected cell.")]
    [LuaBinding("World.Edit.Place", "hit:table;depth:integer;blockId:string;resourceId?:string|nil;coverId?:string|nil;effectId?:string|nil", "boolean", "Place layered material in the adjacent cell.")]
    [LuaBinding("World.Edit.Paint", "hit:table;depth:integer;blockId:string;singleFace:boolean;resourceId?:string|nil;coverId?:string|nil", "boolean", "Paint one face or the whole block.")]
    [LuaBinding("World.Edit.CycleCover", "hit:table;depth:integer", "boolean", "Advance the cover layer at the hit.")]
    [LuaBinding("World.Edit.CycleEffect", "hit:table;depth:integer", "boolean", "Advance the surface effect at the hit.")]
    [LuaBinding("World.Edit.PushFace", "hit:table;depth:integer;delta:number;fallbackMaterial?:string|nil", "boolean", "Push or pull the targeted face.")]
    [LuaBinding("World.Edit.PushCorner", "hit:table;depth:integer;corner:any;dx:number;dy:number;dz:number;fallbackMaterial?:string|nil", "boolean", "Displace the nearest or named corner.")]
    [LuaBinding("World.Edit.Undo", "", "boolean", "Undo the last local edit (local authority only).")]
    [LuaBinding("World.Edit.Redo", "", "boolean", "Redo the last undone local edit (local authority only).")]
    public void BindLua(LuaState lua)
    {
        ArgumentNullException.ThrowIfNull(lua);
        _disabled = false;

        lua.RegisterFunction("World.Edit.IsAvailable", new Func<bool>(() => Host is not null));
        lua.RegisterFunction("World.Edit.IsLocalAuthority", new Func<bool>(() => CanMutate));
        lua.RegisterFunction("World.Edit.GetReach", new Func<float>(() => MathF.Max(1f, _reachProvider())));
        lua.RegisterFunction("World.Edit.GetDefaultGridDepth", new Func<int>(() => Math.Clamp(_defaultDepthProvider(), WorldEditLimits.MinGridDepth, WorldEditLimits.MaxGridDepth)));
        lua.RegisterFunction("World.Edit.GetGridDepthRange", new Func<DynValue>(() =>
        {
            var table = lua.CreateTable();
            table["min"] = WorldEditLimits.MinGridDepth;
            table["max"] = WorldEditLimits.MaxGridDepth;
            return DynValue.NewTable(table);
        }));
        lua.RegisterFunction("World.Edit.GetGridSize", new Func<int, float>(GridSize));
        lua.RegisterFunction("World.Edit.GetChunkWorldSize", new Func<float>(() => Host?.ChunkWorldSize ?? 0f));
        lua.RegisterFunction("World.Edit.GetSculptStep", new Func<float>(() => WorldEditLimits.SculptStep));
        lua.RegisterFunction("World.Edit.GetHistory", new Func<DynValue>(() =>
        {
            var table = lua.CreateTable();
            table["undo"] = Host?.UndoCount ?? 0;
            table["redo"] = Host?.RedoCount ?? 0;
            return DynValue.NewTable(table);
        }));

        lua.RegisterFunction("World.Edit.Select", new Func<DynValue, int, DynValue>((hitValue, depth) =>
        {
            if (Host is not { } host || !TryParseHit(hitValue, out var hit))
                return DynValue.Nil;
            if (!host.TryGetGridSelection(hit, ClampDepth(depth), stepOutward: false, out var selection))
                return DynValue.Nil;
            return EncodeSelection(lua, hit, selection);
        }));

        lua.RegisterFunction("World.Edit.Inspect", new Func<DynValue, DynValue>(hitValue =>
        {
            if (Host is not { } host || !TryParseHit(hitValue, out var hit)
                || !host.TryInspectHitLeaf(hit, out var block, out var resource, out var cover, out var effect))
                return DynValue.Nil;

            var table = lua.CreateTable();
            if (!string.IsNullOrWhiteSpace(block)) table["block"] = block;
            if (!string.IsNullOrWhiteSpace(resource)) table["resource"] = resource;
            if (!string.IsNullOrWhiteSpace(cover)) table["cover"] = cover;
            if (!string.IsNullOrWhiteSpace(effect)) table["effect"] = effect;
            return DynValue.NewTable(table);
        }));

        lua.RegisterFunction("World.Edit.Carve", new Func<DynValue, int, bool>((hitValue, depth) =>
            TryMutate(host => TryParseHit(hitValue, out var hit) && host.TryCarveAtGrid(hit, ClampDepth(depth)))));

        lua.RegisterFunction("World.Edit.Place", new Func<DynValue, int, string, string?, string?, string?, bool>((hitValue, depth, blockId, resourceId, coverId, effectId) =>
            TryMutate(host => TryParseHit(hitValue, out var hit)
                && host.TryPlaceBlockAtGrid(hit, ClampDepth(depth), RequireBlock(blockId), resourceId, coverId, effectId))));

        lua.RegisterFunction("World.Edit.Paint", new Func<DynValue, int, string, bool, string?, string?, bool>((hitValue, depth, blockId, singleFace, resourceId, coverId) =>
            TryMutate(host => TryParseHit(hitValue, out var hit)
                && host.TryPaintAtGrid(hit, ClampDepth(depth), RequireBlock(blockId), singleFace, resourceId, coverId))));

        lua.RegisterFunction("World.Edit.CycleCover", new Func<DynValue, int, bool>((hitValue, depth) =>
            TryMutate(host => TryParseHit(hitValue, out var hit) && host.TryCycleCoverAtGrid(hit, ClampDepth(depth)))));

        lua.RegisterFunction("World.Edit.CycleEffect", new Func<DynValue, int, bool>((hitValue, depth) =>
            TryMutate(host => TryParseHit(hitValue, out var hit) && host.TryCycleEffectAtGrid(hit, ClampDepth(depth)))));

        lua.RegisterFunction("World.Edit.PushFace", new Func<DynValue, int, double, string?, bool>((hitValue, depth, delta, fallbackMaterial) =>
            TryMutate(host => TryParseHit(hitValue, out var hit)
                && float.IsFinite((float)delta)
                && host.TryPushPullFaceAtGrid(hit, ClampDepth(depth), (float)delta, RequireBlock(fallbackMaterial, "stone")))));

        lua.RegisterFunction("World.Edit.PushCorner", new Func<DynValue, int, DynValue, double, double, double, string?, bool>((hitValue, depth, cornerValue, dx, dy, dz, fallbackMaterial) =>
            TryMutate(host => TryParseHit(hitValue, out var hit)
                && TryParseCorner(cornerValue, out var corner)
                && float.IsFinite((float)dx) && float.IsFinite((float)dy) && float.IsFinite((float)dz)
                && host.TryPushPullCornerAtGrid(hit, ClampDepth(depth), corner,
                    new Vector3((float)dx, (float)dy, (float)dz), RequireBlock(fallbackMaterial, "stone")))));

        lua.RegisterFunction("World.Edit.Undo", new Func<bool>(() => CanMutate && Host!.UndoEdit()));
        lua.RegisterFunction("World.Edit.Redo", new Func<bool>(() => CanMutate && Host!.RedoEdit()));
    }

    private bool TryMutate(Func<IWorldEditHost, bool> action)
    {
        if (!CanMutate) return false;
        try
        {
            return action(Host!);
        }
        catch (Exception)
        {
            // A stale path or disposed chunk must not tear down the caller's Lua frame.
            return false;
        }
    }

    private float GridSize(int depth)
    {
        if (Host is not { } host || host.ChunkWorldSize <= 0f)
            return 0f;
        int clamped = Math.Clamp(depth, 1, 7);
        return host.ChunkWorldSize / (1 << clamped);
    }

    private static int ClampDepth(int depth)
        => Math.Clamp(depth, WorldEditLimits.MinGridDepth, WorldEditLimits.MaxGridDepth);

    private static string RequireBlock(string? blockId, string fallback = "stone")
        => string.IsNullOrWhiteSpace(blockId) ? fallback : blockId.Trim();

    private DynValue EncodeSelection(LuaState lua, OctreeRaycastHit hit, GridEditSelection selection)
    {
        var table = EncodeHit(lua, hit).Table;
        table["cellX"] = selection.CellMin.X;
        table["cellY"] = selection.CellMin.Y;
        table["cellZ"] = selection.CellMin.Z;
        table["cellSize"] = selection.CellSize;
        table["selectionDepth"] = selection.Depth;
        table["nearestCorner"] = selection.NearestCorner.ToString();
        table["cornerX"] = selection.NearestCornerWorldPos.X;
        table["cornerY"] = selection.NearestCornerWorldPos.Y;
        table["cornerZ"] = selection.NearestCornerWorldPos.Z;

        var normal = OctreeRaycaster.GetFaceNormal(selection.Face);
        table["faceNormalX"] = normal.X;
        table["faceNormalY"] = normal.Y;
        table["faceNormalZ"] = normal.Z;
        return DynValue.NewTable(table);
    }

    private static DynValue EncodeHit(LuaState lua, OctreeRaycastHit hit)
    {
        var table = lua.CreateTable();
        var normal = OctreeRaycaster.GetFaceNormal(hit.Face);
        table["kind"] = "terrain";
        table["distance"] = hit.Distance;
        table["hitX"] = hit.HitPoint.X;
        table["hitY"] = hit.HitPoint.Y;
        table["hitZ"] = hit.HitPoint.Z;
        table["normalX"] = normal.X;
        table["normalY"] = normal.Y;
        table["normalZ"] = normal.Z;
        table["face"] = hit.Face.ToString();
        table["depth"] = hit.Path.Depth;
        table["chunkX"] = hit.ChunkCoord.X;
        table["chunkY"] = hit.ChunkCoord.Y;
        table["chunkZ"] = hit.ChunkCoord.Z;
        table["leafX"] = hit.LeafMin.X;
        table["leafY"] = hit.LeafMin.Y;
        table["leafZ"] = hit.LeafMin.Z;
        table["leafSize"] = hit.LeafSize;

        var path = lua.CreateTable();
        var segments = hit.Path.Segments;
        for (int i = 0; i < segments.Length; i++)
            path[i + 1] = segments[i];
        table["path"] = path;
        return DynValue.NewTable(table);
    }

    private static bool TryParseHit(DynValue? value, out OctreeRaycastHit hit)
    {
        hit = default;
        if (value is null || value.Type != DataType.Table || value.Table is null)
            return false;

        var table = value.Table;
        if (string.Equals(ReadString(table, "kind"), "entity", StringComparison.OrdinalIgnoreCase))
            return false;

        string? faceText = ReadString(table, "face");
        if (faceText is null || !Enum.TryParse(faceText, ignoreCase: true, out OctreeFace face))
            return false;

        var pathValue = table.Get("path");
        if (pathValue.Type != DataType.Table || pathValue.Table is null)
            return false;

        var segments = new List<byte>(8);
        for (int i = 1; ; i++)
        {
            var segment = pathValue.Table.Get(i);
            if (segment.IsNil())
                break;
            if (segment.Type != DataType.Number)
                return false;
            double raw = segment.Number;
            if (raw < 0 || raw > 7 || raw != Math.Floor(raw))
                return false;
            segments.Add((byte)raw);
            if (segments.Count > 7)
                return false;
        }

        float leafX = ReadFloat(table, "leafX", ReadFloat(table, "cellX", 0f));
        float leafY = ReadFloat(table, "leafY", ReadFloat(table, "cellY", 0f));
        float leafZ = ReadFloat(table, "leafZ", ReadFloat(table, "cellZ", 0f));
        float leafSize = ReadFloat(table, "leafSize", ReadFloat(table, "cellSize", 0f));
        if (!float.IsFinite(leafSize) || leafSize <= 0f)
            return false;

        float hitX = ReadFloat(table, "hitX", leafX + leafSize * 0.5f);
        float hitY = ReadFloat(table, "hitY", leafY + leafSize * 0.5f);
        float hitZ = ReadFloat(table, "hitZ", leafZ + leafSize * 0.5f);

        var coord = new OctreeChunkCoord(
            ReadInt(table, "chunkX", 0),
            ReadInt(table, "chunkY", 0),
            ReadInt(table, "chunkZ", 0));

        hit = new OctreeRaycastHit(
            coord,
            new OctreeNodePath(segments),
            face,
            new Vector3(leafX, leafY, leafZ),
            leafSize,
            new Vector3(hitX, hitY, hitZ),
            ReadFloat(table, "distance", 0f));
        return true;
    }

    private static bool TryParseCorner(DynValue value, out OctreeCorner corner)
    {
        corner = default;
        if (value.Type == DataType.String && Enum.TryParse(value.String, ignoreCase: true, out corner))
            return true;
        if (value.Type == DataType.Number)
        {
            int index = (int)value.Number;
            if (index is >= 0 and <= 7)
            {
                corner = (OctreeCorner)index;
                return true;
            }
        }
        return false;
    }

    private static float ReadFloat(Table table, string key, float fallback)
    {
        var value = table.Get(key);
        return value.Type == DataType.Number && double.IsFinite(value.Number) ? (float)value.Number : fallback;
    }

    private static int ReadInt(Table table, string key, int fallback)
    {
        var value = table.Get(key);
        return value.Type == DataType.Number && double.IsFinite(value.Number) ? (int)value.Number : fallback;
    }

    private static string? ReadString(Table table, string key)
    {
        var value = table.Get(key);
        return value.Type == DataType.String ? value.String : null;
    }
}
