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
using System.Text.Json;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Networking;

public sealed partial class ServerWorldHost
{
    public sealed record TerrainEditRequest(string Action, int Depth, string? BlockId = null, string? ResourceId = null, string? CoverId = null);

    private string HandleTerrainEdit(NetMessage message, string json)
    {
        TerrainEditRequest? request;
        try { request = JsonSerializer.Deserialize<TerrainEditRequest>(json, JsonOpts); }
        catch { request = null; }
        ActionResponse result = request is null
            ? new(false, "Invalid terrain request.") : EditTerrain(message.SenderPeerId, request);
        return JsonSerializer.Serialize(result, JsonOpts);
    }

    public ActionResponse EditTerrain(long peerId, TerrainEditRequest request)
    {
        if (!_players.TryGetValue(peerId, out var player) || !player.IsClientReady || Streamer is null)
            return new(false, "Player is not ready.");
        if (request.Depth is < 1 or > 7 || request.Action is not ("place" or "break"))
            return new(false, "Expected place/break and depth 1..7.");
        request = request with { BlockId = request.BlockId?.Trim(), ResourceId = request.ResourceId?.Trim(), CoverId = request.CoverId?.Trim() };
        if (request.Action == "place" && (string.IsNullOrWhiteSpace(request.BlockId)
            || Streamer.ContentRegistry is null || !Streamer.ContentRegistry.TryGetBlock(request.BlockId, out _)))
            return new(false, "Unknown block.");
        if (request.Action == "place")
        {
            Streamer.ContentRegistry!.TryGetBlock(request.BlockId, out var block);
            request = request with { BlockId = block.Id };
            if (!string.IsNullOrEmpty(request.ResourceId))
            {
                if (!Streamer.ContentRegistry.TryGetResource(request.ResourceId, out var resource)) return new(false, "Unknown resource.");
                request = request with { ResourceId = resource.Id };
            }
            if (!string.IsNullOrEmpty(request.CoverId))
            {
                if (!Streamer.ContentRegistry.TryGetCover(request.CoverId, out var cover)) return new(false, "Unknown cover.");
                request = request with { CoverId = cover.Id };
            }
        }
        Vector3 origin = player.Node.Position + Vector3.UnitY * player.Node.TargetEyeHeight;
        if (!Streamer.TryRaycast(origin, player.Node.GetLookDirection(), _settings.EditReach, out var hit)
            || !Streamer.TryGetGridSelection(hit, request.Depth, request.Action == "place", out var selection))
            return new(false, "No terrain in reach.");
        Vector3 center = selection.CellMin + new Vector3(selection.CellSize * 0.5f);
        if (Vector3.Distance(origin, center) > _settings.EditReach + selection.CellSize)
            return new(false, "Selection is out of reach.");
        var context = PlayerEvent(player);
        context.Set("x", DynValue.NewNumber(center.X));
        context.Set("y", DynValue.NewNumber(center.Y));
        context.Set("z", DynValue.NewNumber(center.Z));
        context.Set("size", DynValue.NewNumber(selection.CellSize));
        context.Set("depth", DynValue.NewNumber(request.Depth));
        context.Set("blockId", request.BlockId is null ? DynValue.Nil : DynValue.NewString(request.BlockId));
        context.Set("resourceId", request.ResourceId is null ? DynValue.Nil : DynValue.NewString(request.ResourceId));
        context.Set("coverId", request.CoverId is null ? DynValue.Nil : DynValue.NewString(request.CoverId));
        string verb = request.Action == "place" ? "place" : "break";
        if (!EmitServerEvent("world.before_" + verb, context, decision: true))
            return new(false, context.Get("reason").CastToString() ?? "Terrain edit rejected.");
        Vector3 postOrigin = player.Node.Position + Vector3.UnitY * player.Node.TargetEyeHeight;
        if (Vector3.Distance(postOrigin, center) > _settings.EditReach + selection.CellSize)
            return new(false, "Selection is out of reach.");
        bool ok = request.Action == "place"
            ? Streamer.TryPlaceBlockAtGrid(hit, request.Depth, request.BlockId!, request.ResourceId, request.CoverId)
            : Streamer.TryCarveAtGrid(hit, request.Depth);
        if (ok) EmitServerEvent(request.Action == "place" ? "world.placed" : "world.broken", context);
        return new(ok, ok ? null : "Terrain content rejected the edit or the selection is unavailable.");
    }
}
