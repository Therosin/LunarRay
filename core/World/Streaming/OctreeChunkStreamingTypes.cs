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

using System.Globalization;
using System.Numerics;

namespace LunarRay.Core.World.Streaming;

public readonly record struct OctreeChunkCoord(int X, int Y, int Z)
{
    public static OctreeChunkCoord FromWorldPosition(Vector3 position, float chunkWorldSize)
    {
        if (chunkWorldSize <= 0) throw new ArgumentOutOfRangeException(nameof(chunkWorldSize));
        int x = (int)MathF.Floor(position.X / chunkWorldSize);
        int y = (int)MathF.Floor(position.Y / chunkWorldSize);
        int z = (int)MathF.Floor(position.Z / chunkWorldSize);
        return new OctreeChunkCoord(x, y, z);
    }

    public Vector3 ToWorldOrigin(float chunkWorldSize)
        => new(X * chunkWorldSize, Y * chunkWorldSize, Z * chunkWorldSize);

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{X},{Y},{Z}");
}

public enum ChunkLifecycleState
{
    Unloaded = 0,
    QueuedForLoad = 1,
    Generating = 2,
    Active = 5,
    QueuedForUnload = 6,
    Unloading = 7,
    Failed = 8,
    /// <summary>Authoritative world data is published.</summary>
    Generated = 9,
}

public sealed record ChunkLifecycleTransition(
    OctreeChunkCoord Coord,
    ChunkLifecycleState From,
    ChunkLifecycleState To,
    string Reason,
    DateTime UtcTimestamp);

public sealed record ChunkGenerationPayload(
    OctreeChunkCoord Coord,
    string DeterministicHash,
    EditableOctreeWorld? WorldData = null);

/// <summary>
/// Named streaming interest anchor keeping chunks loaded around non-player regions
/// (machinery, NPC villages, Lua-controlled simulation zones), optionally persisted with the world.
/// </summary>
public sealed record StreamingAnchor(
    string Id,
    Vector3 Position,
    int RadiusChunks,
    string Owner = "script",
    bool Persist = false);
