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

namespace LunarRay.Core.World.Editor;

/// <summary>Engine limits shared by the terrain edit bindings, custom editors and tests.</summary>
public static class WorldEditLimits
{
    public const int MinGridDepth = 2; // 4.0 units in a 16-unit chunk
    public const int MaxGridDepth = 7; // 0.125 units
    public const float SculptStep = 0.125f;
    public const float MaxFaceOffset = 0.875f;
    public const float MaxCornerOffset = 0.875f;
}

/// <summary>
/// Engine-owned terrain editing capability consumed by <c>World.Edit.*</c> Lua bindings and by
/// custom editors. Implemented by <see cref="Renderer.OctreeChunkStreamer"/>; contains no
/// gameplay rules, tool selection, UI or input handling.
/// </summary>
public interface IWorldEditHost
{
    float ChunkWorldSize { get; }
    int UndoCount { get; }
    int RedoCount { get; }

    bool TryGetGridSelection(OctreeRaycastHit hit, int targetDepth, bool stepOutward, out GridEditSelection selection);
    bool TryInspectHitLeaf(OctreeRaycastHit hit, out string? blockId, out string? resourceId, out string? coverId, out string? effectId);

    bool TryCarveAtGrid(OctreeRaycastHit hit, int targetDepth);
    bool TryPlaceBlockAtGrid(OctreeRaycastHit hit, int targetDepth, string blockId, string? resourceId = null,
        string? coverId = null, string? effectId = null);
    bool TryPaintAtGrid(OctreeRaycastHit hit, int targetDepth, string blockId, bool singleFaceOnly,
        string? resourceId = null, string? coverId = null);
    bool TryCycleCoverAtGrid(OctreeRaycastHit hit, int targetDepth);
    bool TryCycleEffectAtGrid(OctreeRaycastHit hit, int targetDepth);
    bool TryPushPullFaceAtGrid(OctreeRaycastHit hit, int targetDepth, float delta, string fallbackMaterial = "stone");
    bool TryPushPullCornerAtGrid(OctreeRaycastHit hit, int targetDepth, OctreeCorner corner, Vector3 delta,
        string fallbackMaterial = "stone");

    bool UndoEdit();
    bool RedoEdit();
}
