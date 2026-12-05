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

namespace LunarRay.Core.World;

public static class OctreePhase2Validation
{
    public sealed record ValidationReport(
        bool Success,
        string HashA,
        string HashB,
        int CommandCountA,
        int CommandCountB,
        string? FailureReason);

    public static ValidationReport RunDeterministicGenerationScenario(
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        int seed = 1337,
        int depth = 4)
    {
        if (biomeCatalog is null || biomeCatalog.Count == 0)
        {
            return new ValidationReport(
                false,
                string.Empty,
                string.Empty,
                0,
                0,
                "Biome catalog is empty. Ensure Assets/World/Biomes is mounted and readable.");
        }

        var biomeNames = biomeCatalog.Keys.OrderBy(static n => n, StringComparer.Ordinal).ToArray();

        var providerA = new RegionGridBiomeProvider(
            biomeNames,
            regionSize: 256,
            seed: seed);

        var providerB = new RegionGridBiomeProvider(
            biomeNames,
            regionSize: 256,
            seed: seed);

        var settings = new OctreeBiomeGenerationSettings
        {
            Seed = seed,
            TargetDepth = depth,
            OriginX = 0,
            OriginY = 0,
            OriginZ = 0,
        };

        var worldA = new EditableOctreeWorld(OctreeCellState.Empty);
        var resultA = OctreeBiomeTerrainGenerator.GenerateIntoWorld(worldA, providerA, biomeCatalog, settings);

        var worldB = new EditableOctreeWorld(OctreeCellState.Empty);
        var resultB = OctreeBiomeTerrainGenerator.GenerateIntoWorld(worldB, providerB, biomeCatalog, settings);

        bool success = string.Equals(resultA.StateHash, resultB.StateHash, StringComparison.Ordinal)
                       && resultA.AppliedCommandCount == resultB.AppliedCommandCount;

        return new ValidationReport(
            success,
            resultA.StateHash,
            resultB.StateHash,
            resultA.AppliedCommandCount,
            resultB.AppliedCommandCount,
            success ? null : "Deterministic generation mismatch for identical seed/inputs.");
    }
}
