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
using LunarRay.Core.Entities;
using LunarRay.Core.World.Content;

namespace LunarRay.Core.World;

public readonly record struct FluidProbeResult(
    bool IsInFluid,
    bool IsHeadInFluid,
    float SubmersionDepth,
    string? FluidBlockId,
    int Viscosity,
    float DamagePerSec);

public readonly record struct MoveAndSlideResult(
    Vector3 Position,
    Vector3 Velocity,
    bool IsGrounded,
    bool HitWall,
    bool HitCeiling,
    float StepUpDelta,
    FluidProbeResult Fluid);

/// <summary>
/// Engine-level octree collision and fluid immersion solver.
/// Respects corner-displaced sloped top faces for smooth hill walking and provides
/// forgiving auto-step-up, wall sliding, downhill slope snapping, and generic fluid sensing.
/// Gameplay movement feel (acceleration, gravity, coyote time, swimming) lives in Lua scripts.
/// </summary>
public static class OctreeCollider
{
    private const float MaxSubStepDistance = 0.25f;
    private const float SkinEps = 0.004f;

    public static bool IsSolidCollider(EditableOctreeNode? leaf, WorldContentRegistry? registry)
    {
        if (leaf is null || leaf.IsInternal || leaf.LeafState != OctreeCellState.Solid)
            return false;

        if (registry is not null && registry.TryGetBlock(leaf.BlockId, out var def))
            return def.ParsedCollision == VoxelCollision.Solid;

        return true;
    }

    /// <summary>
    /// Computes the exact top surface height of a solid leaf at (worldX, worldZ) by bilinearly
    /// interpolating its four corner displacements and top face offset, matching OctreeMesher geometry.
    /// </summary>
    public static float SampleLeafTopY(EditableOctreeNode leaf, Vector3 leafMin, float leafSize, float worldX, float worldZ)
    {
        float u = Math.Clamp((worldX - leafMin.X) / MathF.Max(leafSize, 1e-5f), 0f, 1f);
        float v = Math.Clamp((worldZ - leafMin.Z) / MathF.Max(leafSize, 1e-5f), 0f, 1f);

        float baseTop = leafMin.Y + leafSize;
        float topOffset = leaf.GetFaceOffset(OctreeFace.Top) * leafSize;

        float y00 = baseTop + (leaf.GetCornerDisplacement(OctreeCorner.TopLeftFront).Y * leafSize) + topOffset;
        float y10 = baseTop + (leaf.GetCornerDisplacement(OctreeCorner.TopRightFront).Y * leafSize) + topOffset;
        float y01 = baseTop + (leaf.GetCornerDisplacement(OctreeCorner.TopLeftBack).Y * leafSize) + topOffset;
        float y11 = baseTop + (leaf.GetCornerDisplacement(OctreeCorner.TopRightBack).Y * leafSize) + topOffset;

        float a = y00 + ((y10 - y00) * u);
        float b = y01 + ((y11 - y01) * u);
        float h = a + ((b - a) * v);

        return Math.Clamp(h, leafMin.Y, leafMin.Y + leafSize + MathF.Max(0f, topOffset));
    }

    public static FluidProbeResult SampleFluid(
        OctreeChunkStreamer streamer,
        Vector3 feetPos,
        float height,
        float eyeHeight)
    {
        var registry = streamer.ContentRegistry;
        if (registry is null)
            return default;

        bool feetFluid = TryProbeFluidAtPoint(streamer, registry, new Vector3(feetPos.X, feetPos.Y + 0.14f, feetPos.Z), out var feetDef);
        bool waistFluid = TryProbeFluidAtPoint(streamer, registry, new Vector3(feetPos.X, feetPos.Y + (height * 0.50f), feetPos.Z), out var waistDef);
        bool headFluid = TryProbeFluidAtPoint(streamer, registry, new Vector3(feetPos.X, feetPos.Y + eyeHeight, feetPos.Z), out var headDef);

        bool inFluid = feetFluid || waistFluid || headFluid;
        if (!inFluid)
            return default;

        BlockDefinition activeDef = headDef ?? waistDef ?? feetDef!;
        var props = activeDef.Fluid ?? new FluidProperties();

        float submersion = 0f;
        if (headFluid) submersion = 1.0f;
        else if (waistFluid) submersion = 0.65f;
        else if (feetFluid) submersion = 0.30f;

        return new FluidProbeResult(
            IsInFluid: true,
            IsHeadInFluid: headFluid,
            SubmersionDepth: submersion,
            FluidBlockId: activeDef.Id,
            Viscosity: Math.Max(1, props.Viscosity),
            DamagePerSec: MathF.Max(0f, props.DamagePerSec));
    }

    public static MoveAndSlideResult MoveAndSlide(
        OctreeChunkStreamer? streamer,
        Vector3 feetPos,
        Vector3 velocity,
        float radius,
        float height,
        float stepHeight,
        bool wasGrounded,
        float dt,
        EntityManager? entityManager = null,
        EntityNode? ignoredEntity = null)
    {
        if (dt <= 0f)
        {
            var fluidIdle = streamer is not null
                ? SampleFluid(streamer, feetPos, height, MathF.Min(height * 0.9f, height - 0.15f))
                : default;
            return new MoveAndSlideResult(feetPos, velocity, wasGrounded, false, false, 0f, fluidIdle);
        }

        radius = Math.Clamp(radius, 0.12f, 1.5f);
        height = Math.Clamp(height, 0.5f, 4.0f);
        stepHeight = Math.Clamp(stepHeight, 0f, 1.5f);

        // Safety floor while spawn/nearby chunk is still generating asynchronously
        if (streamer is not null && !streamer.IsChunkLoadedAt(new Vector3(feetPos.X, MathF.Max(0.5f, feetPos.Y), feetPos.Z)))
        {
            float fallbackY = streamer.SampleTerrainHeightAt(feetPos.X, feetPos.Z);
            var safePos = new Vector3(
                feetPos.X + (velocity.X * dt),
                MathF.Max(feetPos.Y + (velocity.Y * dt), fallbackY),
                feetPos.Z + (velocity.Z * dt));
            bool safeGround = safePos.Y <= fallbackY + 0.05f;
            var safeVel = safeGround && velocity.Y < 0f ? new Vector3(velocity.X, 0f, velocity.Z) : velocity;
            var safeFluid = SampleFluid(streamer, safePos, height, height - 0.18f);
            return new MoveAndSlideResult(safePos, safeVel, safeGround, false, false, 0f, safeFluid);
        }

        var totalDisp = velocity * dt;
        float maxAxis = MathF.Max(MathF.Abs(totalDisp.X), MathF.Max(MathF.Abs(totalDisp.Y), MathF.Abs(totalDisp.Z)));
        int subSteps = Math.Clamp((int)MathF.Ceiling(maxAxis / MaxSubStepDistance), 1, 8);
        float subDt = dt / subSteps;

        var pos = feetPos;
        var vel = velocity;
        bool grounded = wasGrounded;
        bool hitWall = false;
        bool hitCeiling = false;
        float totalStepUp = 0f;
        List<SolidColliderBox>? entityBoxScratch = entityManager is not null ? new List<SolidColliderBox>(8) : null;

        for (int s = 0; s < subSteps; s++)
        {
            // 1. Horizontal X axis with auto step-up
            float dx = vel.X * subDt;
            if (MathF.Abs(dx) > 1e-6f)
            {
                if (TryMoveHorizontalAxis(streamer, entityManager, entityBoxScratch, ignoredEntity, pos, dx, 0f, radius, height, stepHeight, out var nextPos, out float stepDelta))
                {
                    pos = nextPos;
                    totalStepUp += stepDelta;
                    if (stepDelta > 0.001f)
                        grounded = true;
                }
                else
                {
                    vel.X = 0f;
                    hitWall = true;
                }
            }

            // 2. Horizontal Z axis with auto step-up
            float dz = vel.Z * subDt;
            if (MathF.Abs(dz) > 1e-6f)
            {
                if (TryMoveHorizontalAxis(streamer, entityManager, entityBoxScratch, ignoredEntity, pos, 0f, dz, radius, height, stepHeight, out var nextPos, out float stepDelta))
                {
                    pos = nextPos;
                    totalStepUp += stepDelta;
                    if (stepDelta > 0.001f)
                        grounded = true;
                }
                else
                {
                    vel.Z = 0f;
                    hitWall = true;
                }
            }

            // 3. Vertical Y sweep + floor landing + downhill slope snap
            float prevY = pos.Y;
            float dy = vel.Y * subDt;
            float targetY = prevY + dy;

            if (vel.Y <= 0f)
            {
                float searchTop = prevY + 0.16f;
                float searchBottom = targetY - (grounded ? 0.42f : 0.04f);
                if (TryFindHighestFloor(streamer, entityManager, entityBoxScratch, ignoredEntity, pos.X, pos.Z, radius, searchBottom, searchTop, out float floorY))
                {
                    if (targetY <= floorY + 0.02f)
                    {
                        pos.Y = floorY;
                        vel.Y = 0f;
                        grounded = true;
                    }
                    else if (grounded && (targetY - floorY) <= 0.42f)
                    {
                        // Smooth downhill slope snap so walking down hills never bunny-hops
                        pos.Y = floorY;
                        vel.Y = 0f;
                        grounded = true;
                    }
                    else
                    {
                        pos.Y = targetY;
                        grounded = false;
                    }
                }
                else
                {
                    pos.Y = targetY;
                    grounded = false;
                }
            }
            else
            {
                // Ascending: check ceiling clearance
                grounded = false;
                if (TryFindLowestCeiling(streamer, entityManager, entityBoxScratch, ignoredEntity, pos.X, pos.Z, radius, prevY + height - 0.05f, targetY + height, out float ceilingY))
                {
                    pos.Y = MathF.Min(targetY, ceilingY - height - SkinEps);
                    vel.Y = 0f;
                    hitCeiling = true;
                }
                else
                {
                    pos.Y = targetY;
                }
            }

            // World floor guard (never fall below Y = 0)
            if (pos.Y < 0.05f)
            {
                pos.Y = 0.05f;
                if (vel.Y < 0f) vel.Y = 0f;
                grounded = true;
            }
        }

        var fluid = streamer is not null
            ? SampleFluid(streamer, pos, height, MathF.Min(height * 0.9f, height - 0.16f))
            : default;
        return new MoveAndSlideResult(pos, vel, grounded, hitWall, hitCeiling, totalStepUp, fluid);
    }

    private static bool TryMoveHorizontalAxis(
        OctreeChunkStreamer? streamer,
        EntityManager? entityManager,
        List<SolidColliderBox>? entityBoxes,
        EntityNode? ignoredEntity,
        Vector3 pos,
        float dx,
        float dz,
        float radius,
        float height,
        float stepHeight,
        out Vector3 nextPos,
        out float stepUpDelta)
    {
        nextPos = new Vector3(pos.X + dx, pos.Y, pos.Z + dz);
        stepUpDelta = 0f;

        float requiredStepY = pos.Y;
        bool blocked = false;

        if (streamer is not null)
        {
            var registry = streamer.ContentRegistry;
            int minX = (int)MathF.Floor(nextPos.X - radius);
            int maxX = (int)MathF.Floor(nextPos.X + radius);
            int minZ = (int)MathF.Floor(nextPos.Z - radius);
            int maxZ = (int)MathF.Floor(nextPos.Z + radius);
            int minY = (int)MathF.Floor(pos.Y - 0.05f);
            int maxY = (int)MathF.Floor(pos.Y + height - 0.04f);

            for (int vy = minY; vy <= maxY; vy++)
            {
                for (int vx = minX; vx <= maxX; vx++)
                {
                    for (int vz = minZ; vz <= maxZ; vz++)
                    {
                        if (!streamer.TryGetLeafAtWorldPoint(new Vector3(vx + 0.5f, vy + 0.5f, vz + 0.5f), out var leaf, out var lMin, out float lSize))
                            continue;

                        if (!IsSolidCollider(leaf, registry))
                            continue;

                        if (!IntersectsHorizontalBox(nextPos.X, nextPos.Z, radius, lMin, lSize, leaf!))
                            continue;

                        float effectiveTopY = ComputeFootprintMaxTopY(leaf!, lMin, lSize, nextPos.X, nextPos.Z, radius);
                        float bottomY = lMin.Y + MathF.Max(0f, -leaf!.GetFaceOffset(OctreeFace.Bottom) * lSize);

                        // Completely below feet or completely above head
                        if (effectiveTopY <= pos.Y + 0.04f || bottomY >= pos.Y + height - 0.04f)
                            continue;

                        // Can we step up onto this slope / ledge?
                        if (effectiveTopY <= pos.Y + stepHeight)
                        {
                            if (effectiveTopY > requiredStepY)
                                requiredStepY = effectiveTopY;
                        }
                        else
                        {
                            blocked = true;
                            break;
                        }
                    }
                    if (blocked) break;
                }
                if (blocked) break;
            }
        }

        if (!blocked && entityManager is not null && entityBoxes is not null)
        {
            entityManager.CollectSolidBoxesInAabb(
                new Vector3(nextPos.X - radius, pos.Y - 0.05f, nextPos.Z - radius),
                new Vector3(nextPos.X + radius, pos.Y + height, nextPos.Z + radius),
                entityBoxes, ignoredEntity);

            for (int i = 0; i < entityBoxes.Count; i++)
            {
                var box = entityBoxes[i];
                if (!IntersectsHorizontalAabb(nextPos.X, nextPos.Z, radius, box.Min, box.Max))
                    continue;
                if (box.Max.Y <= pos.Y + 0.04f || box.Min.Y >= pos.Y + height - 0.04f)
                    continue;

                // Anti-trap: if player was already overlapping this solid entity (e.g. door closed on them), let them exit cleanly.
                if (IntersectsHorizontalAabb(pos.X, pos.Z, radius, box.Min, box.Max))
                    continue;

                if (box.Max.Y <= pos.Y + stepHeight)
                {
                    if (box.Max.Y > requiredStepY)
                        requiredStepY = box.Max.Y;
                }
                else
                {
                    blocked = true;
                    break;
                }
            }
        }

        if (blocked)
            return false;

        if (requiredStepY > pos.Y + 0.001f)
        {
            // Verify the player's body + head fit cleanly at the stepped-up elevation
            if (HasBodyOverlap(streamer, entityManager, entityBoxes, ignoredEntity, nextPos.X, requiredStepY + 0.04f, nextPos.Z, radius, height - 0.06f))
                return false;

            stepUpDelta = requiredStepY - pos.Y;
            nextPos.Y = requiredStepY;
        }

        return true;
    }

    private static bool HasBodyOverlap(
        OctreeChunkStreamer? streamer,
        EntityManager? entityManager,
        List<SolidColliderBox>? entityBoxes,
        EntityNode? ignoredEntity,
        float cx,
        float minFootY,
        float cz,
        float radius,
        float checkHeight)
    {
        if (streamer is not null)
        {
            var registry = streamer.ContentRegistry;
            int minX = (int)MathF.Floor(cx - radius);
            int maxX = (int)MathF.Floor(cx + radius);
            int minZ = (int)MathF.Floor(cz - radius);
            int maxZ = (int)MathF.Floor(cz + radius);
            int minY = (int)MathF.Floor(minFootY);
            int maxY = (int)MathF.Floor(minFootY + checkHeight);

            for (int vy = minY; vy <= maxY; vy++)
            {
                for (int vx = minX; vx <= maxX; vx++)
                {
                    for (int vz = minZ; vz <= maxZ; vz++)
                    {
                        if (!streamer.TryGetLeafAtWorldPoint(new Vector3(vx + 0.5f, vy + 0.5f, vz + 0.5f), out var leaf, out var lMin, out float lSize))
                            continue;

                        if (!IsSolidCollider(leaf, registry))
                            continue;

                        if (!IntersectsHorizontalBox(cx, cz, radius, lMin, lSize, leaf!))
                            continue;

                        float effectiveTopY = ComputeFootprintMaxTopY(leaf!, lMin, lSize, cx, cz, radius);
                        float bottomY = lMin.Y;

                        if (effectiveTopY > minFootY + 0.02f && bottomY < minFootY + checkHeight)
                            return true;
                    }
                }
            }
        }

        if (entityManager is not null && entityBoxes is not null)
        {
            entityManager.CollectSolidBoxesInAabb(
                new Vector3(cx - radius, minFootY, cz - radius),
                new Vector3(cx + radius, minFootY + checkHeight, cz + radius),
                entityBoxes, ignoredEntity);

            for (int i = 0; i < entityBoxes.Count; i++)
            {
                var box = entityBoxes[i];
                if (!IntersectsHorizontalAabb(cx, cz, radius, box.Min, box.Max))
                    continue;
                if (box.Max.Y > minFootY + 0.02f && box.Min.Y < minFootY + checkHeight)
                    return true;
            }
        }

        return false;
    }

    private static bool TryFindHighestFloor(
        OctreeChunkStreamer? streamer,
        EntityManager? entityManager,
        List<SolidColliderBox>? entityBoxes,
        EntityNode? ignoredEntity,
        float cx,
        float cz,
        float radius,
        float minSearchY,
        float maxSearchY,
        out float highestFloorY)
    {
        highestFloorY = float.NegativeInfinity;
        bool found = false;

        if (streamer is not null)
        {
            var registry = streamer.ContentRegistry;
            int minX = (int)MathF.Floor(cx - radius);
            int maxX = (int)MathF.Floor(cx + radius);
            int minZ = (int)MathF.Floor(cz - radius);
            int maxZ = (int)MathF.Floor(cz + radius);
            int minY = Math.Max(0, (int)MathF.Floor(minSearchY - 1f));
            int maxY = (int)MathF.Floor(maxSearchY);

            for (int vy = maxY; vy >= minY; vy--)
            {
                for (int vx = minX; vx <= maxX; vx++)
                {
                    for (int vz = minZ; vz <= maxZ; vz++)
                    {
                        if (!streamer.TryGetLeafAtWorldPoint(new Vector3(vx + 0.5f, vy + 0.5f, vz + 0.5f), out var leaf, out var lMin, out float lSize))
                            continue;

                        if (!IsSolidCollider(leaf, registry))
                            continue;

                        if (!IntersectsHorizontalBox(cx, cz, radius, lMin, lSize, leaf!))
                            continue;

                        float topY = ComputeFootprintMaxTopY(leaf!, lMin, lSize, cx, cz, radius);
                        if (topY <= maxSearchY && topY >= minSearchY && topY > highestFloorY)
                        {
                            highestFloorY = topY;
                            found = true;
                        }
                    }
                }
            }
        }

        if (entityManager is not null && entityBoxes is not null)
        {
            entityManager.CollectSolidBoxesInAabb(
                new Vector3(cx - radius, minSearchY - 1f, cz - radius),
                new Vector3(cx + radius, maxSearchY, cz + radius),
                entityBoxes, ignoredEntity);

            for (int i = 0; i < entityBoxes.Count; i++)
            {
                var box = entityBoxes[i];
                if (!IntersectsHorizontalAabb(cx, cz, radius, box.Min, box.Max))
                    continue;
                if (box.Max.Y <= maxSearchY && box.Max.Y >= minSearchY && box.Max.Y > highestFloorY)
                {
                    highestFloorY = box.Max.Y;
                    found = true;
                }
            }
        }

        return found;
    }

    private static bool TryFindLowestCeiling(
        OctreeChunkStreamer? streamer,
        EntityManager? entityManager,
        List<SolidColliderBox>? entityBoxes,
        EntityNode? ignoredEntity,
        float cx,
        float cz,
        float radius,
        float startHeadY,
        float endHeadY,
        out float lowestCeilingY)
    {
        lowestCeilingY = float.PositiveInfinity;
        bool found = false;

        if (streamer is not null)
        {
            var registry = streamer.ContentRegistry;
            int minX = (int)MathF.Floor(cx - radius);
            int maxX = (int)MathF.Floor(cx + radius);
            int minZ = (int)MathF.Floor(cz - radius);
            int maxZ = (int)MathF.Floor(cz + radius);
            int minY = (int)MathF.Floor(startHeadY);
            int maxY = (int)MathF.Floor(endHeadY);

            for (int vy = minY; vy <= maxY; vy++)
            {
                for (int vx = minX; vx <= maxX; vx++)
                {
                    for (int vz = minZ; vz <= maxZ; vz++)
                    {
                        if (!streamer.TryGetLeafAtWorldPoint(new Vector3(vx + 0.5f, vy + 0.5f, vz + 0.5f), out var leaf, out var lMin, out float lSize))
                            continue;

                        if (!IsSolidCollider(leaf, registry))
                            continue;

                        if (!IntersectsHorizontalBox(cx, cz, radius, lMin, lSize, leaf!))
                            continue;

                        float bottomY = lMin.Y;
                        if (bottomY >= startHeadY - 0.1f && bottomY <= endHeadY && bottomY < lowestCeilingY)
                        {
                            lowestCeilingY = bottomY;
                            found = true;
                        }
                    }
                }
            }
        }

        if (entityManager is not null && entityBoxes is not null)
        {
            entityManager.CollectSolidBoxesInAabb(
                new Vector3(cx - radius, startHeadY - 0.1f, cz - radius),
                new Vector3(cx + radius, endHeadY, cz + radius),
                entityBoxes, ignoredEntity);

            for (int i = 0; i < entityBoxes.Count; i++)
            {
                var box = entityBoxes[i];
                if (!IntersectsHorizontalAabb(cx, cz, radius, box.Min, box.Max))
                    continue;
                if (box.Min.Y >= startHeadY - 0.1f && box.Min.Y <= endHeadY && box.Min.Y < lowestCeilingY)
                {
                    lowestCeilingY = box.Min.Y;
                    found = true;
                }
            }
        }

        return found;
    }

    private static bool IntersectsHorizontalAabb(
        float cx,
        float cz,
        float radius,
        Vector3 min,
        Vector3 max)
    {
        return (cx + radius) > min.X + 1e-4f
            && (cx - radius) < max.X - 1e-4f
            && (cz + radius) > min.Z + 1e-4f
            && (cz - radius) < max.Z - 1e-4f;
    }

    private static bool IntersectsHorizontalBox(
        float cx,
        float cz,
        float radius,
        Vector3 leafMin,
        float leafSize,
        EditableOctreeNode leaf)
    {
        float minX = leafMin.X - (leaf.GetFaceOffset(OctreeFace.Left) * leafSize);
        float maxX = leafMin.X + leafSize + (leaf.GetFaceOffset(OctreeFace.Right) * leafSize);
        float minZ = leafMin.Z - (leaf.GetFaceOffset(OctreeFace.Front) * leafSize);
        float maxZ = leafMin.Z + leafSize + (leaf.GetFaceOffset(OctreeFace.Back) * leafSize);

        return (cx + radius) > minX + 1e-4f
            && (cx - radius) < maxX - 1e-4f
            && (cz + radius) > minZ + 1e-4f
            && (cz - radius) < maxZ - 1e-4f;
    }

    private static float ComputeFootprintMaxTopY(
        EditableOctreeNode leaf,
        Vector3 leafMin,
        float leafSize,
        float cx,
        float cz,
        float radius)
    {
        // Fast path for flat undeformed cubes
        if (!leaf.HasAnyGeometryDeformation)
            return leafMin.Y + leafSize;

        float x0 = Math.Clamp(cx - radius, leafMin.X, leafMin.X + leafSize);
        float x1 = Math.Clamp(cx + radius, leafMin.X, leafMin.X + leafSize);
        float z0 = Math.Clamp(cz - radius, leafMin.Z, leafMin.Z + leafSize);
        float z1 = Math.Clamp(cz + radius, leafMin.Z, leafMin.Z + leafSize);
        float mx = (x0 + x1) * 0.5f;
        float mz = (z0 + z1) * 0.5f;

        float h = SampleLeafTopY(leaf, leafMin, leafSize, mx, mz);
        h = MathF.Max(h, SampleLeafTopY(leaf, leafMin, leafSize, x0, z0));
        h = MathF.Max(h, SampleLeafTopY(leaf, leafMin, leafSize, x1, z0));
        h = MathF.Max(h, SampleLeafTopY(leaf, leafMin, leafSize, x0, z1));
        h = MathF.Max(h, SampleLeafTopY(leaf, leafMin, leafSize, x1, z1));
        return h;
    }

    private static bool TryProbeFluidAtPoint(
        OctreeChunkStreamer streamer,
        WorldContentRegistry registry,
        Vector3 point,
        out BlockDefinition? fluidDef)
    {
        fluidDef = null;
        if (!streamer.TryGetLeafAtWorldPoint(point, out var leaf, out var leafMin, out float leafSize) || leaf is null)
            return false;

        if (leaf.LeafState != OctreeCellState.Solid)
            return false;

        // Direct fluid voxel
        if (registry.TryGetBlock(leaf.BlockId, out var def) && def.IsFluid)
        {
            float topY = leaf.FluidLevel == 0
                ? (leafMin.Y + leafSize) - MathF.Min(OctreeBiomeTerrainGenerator.WaterSurfaceRecess, leafSize * 0.12f)
                : leafMin.Y + (leafSize * Math.Clamp(leaf.FluidLevel / 7.5f, 0.14f, 0.86f));
            if (point.Y <= topY + 0.05f)
            {
                fluidDef = def;
                return true;
            }
            return false;
        }

        // Waterlogged / submerged shoreline terrain voxel
        if (!string.IsNullOrWhiteSpace(leaf.SubmergedFluidId)
            && registry.TryGetBlock(leaf.SubmergedFluidId, out var subDef)
            && subDef.IsFluid)
        {
            float waterTopY = (leafMin.Y + leafSize) - MathF.Min(OctreeBiomeTerrainGenerator.WaterSurfaceRecess, leafSize * 0.12f);
            if (point.Y <= waterTopY + 0.02f)
            {
                fluidDef = subDef;
                return true;
            }
        }

        return false;
    }
}
