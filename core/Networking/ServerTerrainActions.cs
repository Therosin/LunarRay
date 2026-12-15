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
using System.Text.Json;
using LunarRay.Core.World;
using LunarRay.Core.World.Editor;
using MoonSharp.Interpreter;

namespace LunarRay.Core.Networking;

public sealed partial class ServerWorldHost
{
    /// <summary>
    /// Authoritative terrain edit request. The legacy place/break fields stay first so existing
    /// clients and JSON payloads remain compatible; editor operations use the additional fields.
    /// </summary>
    public sealed record TerrainEditRequest(
        string Action,
        int Depth,
        string? BlockId = null,
        string? ResourceId = null,
        string? CoverId = null,
        string? EffectId = null,
        bool SingleFace = false,
        float Delta = 0f,
        float DeltaX = 0f,
        float DeltaY = 0f,
        float DeltaZ = 0f,
        string? Corner = null);

    private static readonly string[] TerrainEditActions =
        ["place", "break", "paint", "cover", "effect", "push_face", "push_corner"];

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

        string action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (request.Depth is < 1 or > 7)
            return new(false, "Expected an edit depth 1..7.");
        if (action is "undo" or "redo")
            return new(false, "Undo and redo are not available to multiplayer clients.");
        if (!TerrainEditActions.Contains(action))
            return new(false, "Unsupported terrain edit action.");

        bool usesBlock = action is "place" or "paint" or "push_face" or "push_corner";
        bool usesLayers = action is "place" or "paint";
        bool usesEffect = action is "place";

        string? blockId = Trim(request.BlockId);
        string? resourceId = Trim(request.ResourceId);
        string? coverId = Trim(request.CoverId);
        string? effectId = Trim(request.EffectId);

        if (!usesBlock)
            blockId = null;

        if (usesBlock && Streamer.ContentRegistry is null)
            return new(false, "Terrain content is unavailable.");

        if (usesBlock)
        {
            if (string.IsNullOrWhiteSpace(blockId))
            {
                if (action is "place" or "paint")
                    return new(false, "A block id is required.");
                blockId = "stone";
            }

            if (!Streamer.ContentRegistry!.TryGetBlock(blockId, out var block))
                return new(false, "Unknown block.");
            blockId = block.Id;
        }

        if (usesLayers)
        {
            if (!string.IsNullOrEmpty(resourceId))
            {
                if (!Streamer.ContentRegistry!.TryGetResource(resourceId, out var resource))
                    return new(false, "Unknown resource.");
                resourceId = resource.Id;
            }
            if (!string.IsNullOrEmpty(coverId))
            {
                if (!Streamer.ContentRegistry!.TryGetCover(coverId, out var cover))
                    return new(false, "Unknown cover.");
                coverId = cover.Id;
            }
        }
        else
        {
            resourceId = null;
            coverId = null;
        }

        if (usesEffect && !string.IsNullOrEmpty(effectId))
        {
            if (!Streamer.ContentRegistry!.TryGetEffect(effectId, out var effect))
                return new(false, "Unknown effect.");
            effectId = effect.Id;
        }
        else if (!usesEffect)
        {
            effectId = null;
        }

        float delta = request.Delta;
        var cornerDelta = new Vector3(request.DeltaX, request.DeltaY, request.DeltaZ);
        OctreeCorner corner = OctreeCorner.TopLeftFront;
        switch (action)
        {
            case "push_face":
                if (!float.IsFinite(delta) || MathF.Abs(delta) < 1e-5f)
                    return new(false, "A finite, non-zero face delta is required.");
                delta = Math.Clamp(delta, -WorldEditLimits.MaxFaceOffset, WorldEditLimits.MaxFaceOffset);
                break;
            case "push_corner":
                if (!float.IsFinite(cornerDelta.X) || !float.IsFinite(cornerDelta.Y) || !float.IsFinite(cornerDelta.Z))
                    return new(false, "Finite corner deltas are required.");
                cornerDelta = new Vector3(
                    Math.Clamp(cornerDelta.X, -WorldEditLimits.MaxCornerOffset, WorldEditLimits.MaxCornerOffset),
                    Math.Clamp(cornerDelta.Y, -WorldEditLimits.MaxCornerOffset, WorldEditLimits.MaxCornerOffset),
                    Math.Clamp(cornerDelta.Z, -WorldEditLimits.MaxCornerOffset, WorldEditLimits.MaxCornerOffset));
                if (cornerDelta.LengthSquared() < 1e-8f)
                    return new(false, "A non-zero corner delta is required.");
                if (string.IsNullOrWhiteSpace(request.Corner)
                    || !Enum.TryParse(request.Corner, ignoreCase: true, out corner))
                    return new(false, "Unknown corner.");
                break;
        }

        Vector3 origin = player.Node.Position + Vector3.UnitY * player.Node.TargetEyeHeight;
        if (!Streamer.TryRaycast(origin, player.Node.GetLookDirection(), _settings.EditReach, out var hit)
            || !Streamer.TryGetGridSelection(hit, request.Depth, action == "place", out var selection))
            return new(false, "No terrain in reach.");
        Vector3 center = selection.CellMin + new Vector3(selection.CellSize * 0.5f);
        if (Vector3.Distance(origin, center) > _settings.EditReach + selection.CellSize)
            return new(false, "Selection is out of reach.");

        var context = PlayerEvent(player);
        context.Set("op", DynValue.NewString(action));
        context.Set("x", DynValue.NewNumber(center.X));
        context.Set("y", DynValue.NewNumber(center.Y));
        context.Set("z", DynValue.NewNumber(center.Z));
        context.Set("size", DynValue.NewNumber(selection.CellSize));
        context.Set("depth", DynValue.NewNumber(request.Depth));
        context.Set("blockId", blockId is null ? DynValue.Nil : DynValue.NewString(blockId));
        context.Set("resourceId", resourceId is null ? DynValue.Nil : DynValue.NewString(resourceId));
        context.Set("coverId", coverId is null ? DynValue.Nil : DynValue.NewString(coverId));
        context.Set("effectId", effectId is null ? DynValue.Nil : DynValue.NewString(effectId));
        context.Set("singleFace", DynValue.NewBoolean(request.SingleFace));
        context.Set("delta", DynValue.NewNumber(delta));
        context.Set("deltaX", DynValue.NewNumber(cornerDelta.X));
        context.Set("deltaY", DynValue.NewNumber(cornerDelta.Y));
        context.Set("deltaZ", DynValue.NewNumber(cornerDelta.Z));
        context.Set("corner", action == "push_corner" ? DynValue.NewString(corner.ToString()) : DynValue.Nil);

        // Editor-only operations have a second, generic gate so a server can grant ordinary
        // place/break gameplay without exposing the full terrain editor.
        if (action is not ("place" or "break")
            && !EmitServerEvent("world.before_edit", context, decision: true))
            return new(false, context.Get("reason").CastToString() ?? "Terrain editor is not permitted.");

        string beforeEvent = action switch
        {
            "place" => "world.before_place",
            "break" => "world.before_break",
            "paint" => "world.before_paint",
            "cover" => "world.before_cover",
            "effect" => "world.before_effect",
            _ => "world.before_sculpt",
        };
        if (!EmitServerEvent(beforeEvent, context, decision: true))
            return new(false, context.Get("reason").CastToString() ?? "Terrain edit rejected.");

        Vector3 postOrigin = player.Node.Position + Vector3.UnitY * player.Node.TargetEyeHeight;
        if (Vector3.Distance(postOrigin, center) > _settings.EditReach + selection.CellSize)
            return new(false, "Selection is out of reach.");

        bool ok = action switch
        {
            "place" => Streamer.TryPlaceBlockAtGrid(hit, request.Depth, blockId!, resourceId, coverId, effectId),
            "break" => Streamer.TryCarveAtGrid(hit, request.Depth),
            "paint" => Streamer.TryPaintAtGrid(hit, request.Depth, blockId!, request.SingleFace, resourceId, coverId),
            "cover" => Streamer.TryCycleCoverAtGrid(hit, request.Depth),
            "effect" => Streamer.TryCycleEffectAtGrid(hit, request.Depth),
            "push_face" => Streamer.TryPushPullFaceAtGrid(hit, request.Depth, delta, blockId ?? "stone"),
            "push_corner" => Streamer.TryPushPullCornerAtGrid(hit, request.Depth, corner, cornerDelta, blockId ?? "stone"),
            _ => false,
        };

        if (ok)
        {
            string afterEvent = action switch
            {
                "place" => "world.placed",
                "break" => "world.broken",
                "paint" => "world.painted",
                "cover" => "world.covered",
                "effect" => "world.effected",
                _ => "world.sculpted",
            };
            EmitServerEvent(afterEvent, context);
        }

        return new(ok, ok ? null : "Terrain content rejected the edit or the selection is unavailable.");
    }

    private static string? Trim(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
