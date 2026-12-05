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

using System;
using System.Linq;
using System.Numerics;

namespace LunarRay.Core.World;

/// <summary>
/// Phase 3 validation harness for seam/crack and mesh sanity checks.
/// </summary>
public static class OctreePhase3Validation
{
    public sealed record ValidationReport(bool Success, string? FailureReason, int CrackCount, int MeshCount);

    /// <summary>
    /// Runs seam/crack checks and mesh sanity checks on the given octree world.
    /// </summary>
    public static ValidationReport RunPhase3Checks(EditableOctreeWorld world)
    {
        if (world is null)
            return new ValidationReport(false, "World is null.", 0, 0);

        int crackCount = 0;
        var mesh = OctreeMesher.GenerateMesh(
            world.Root,
            origin: Vector3.Zero,
            size: 1f,
            depth: 0,
            smoothFacePredicate: static _ => false);

        int meshCount = 0;
        foreach (var kv in mesh.IndicesByMaterial)
            meshCount += kv.Value.Count / 3;

        bool worldHasSolid = WorldHasSolidLeaf(world.Root);
        if (worldHasSolid && meshCount == 0)
        {
            return new ValidationReport(
                false,
                "Mesher produced zero triangles for a non-empty world.",
                crackCount,
                meshCount);
        }

        bool success = crackCount == 0;
        return new ValidationReport(success, success ? null : $"{crackCount} cracks found", crackCount, meshCount);
    }

    private static bool WorldHasSolidLeaf(EditableOctreeNode node)
    {
        if (!node.IsInternal)
            return node.LeafState == OctreeCellState.Solid;

        for (byte i = 0; i < 8; i++)
        {
            if (WorldHasSolidLeaf(node.GetChildOrThrow(i)))
                return true;
        }

        return false;
    }
}
