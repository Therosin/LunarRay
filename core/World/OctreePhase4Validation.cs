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
using System.Threading;
using LunarRay.Core.World.Streaming;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.World;

public static class OctreePhase4Validation
{
    public sealed record ValidationReport(
        bool Success,
        string? FailureReason,
        int TransitionCount,
        string ReplayHash);

    public static ValidationReport RunPersistenceReplayScenario()
    {
        var journal = new InMemoryWorldJournalStub("phase4");
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var initialHash = world.ComputeDeterministicStateHash();

        var command = new SetLeafStateCommand(OctreeNodePath.Root, OctreeCellState.Solid);
        var result = world.Execute(command);
        if (!result.Success)
        {
            return new ValidationReport(false, result.Failure ?? "Initial edit failed.", 0, string.Empty);
        }

        var expectedHash = result.StateHashAfter ?? world.ComputeDeterministicStateHash();
        journal.AppendSnapshot(new WorldJournalChunkSnapshot(new OctreeChunkCoord(0, 0, 0), initialHash, 1, DateTime.UtcNow));
        journal.AppendDelta(new WorldJournalDelta(2, new OctreeChunkCoord(0, 0, 0), command.Name, expectedHash));

        var replayWorld = new EditableOctreeWorld(OctreeCellState.Empty);
        int transitionCount = 0;
        string? replayFailure = null;
        var replayReport = journal.ReplayDeterministic(delta =>
        {
            if (!string.Equals(delta.CommandName, command.Name, StringComparison.Ordinal))
            {
                replayFailure = $"Unexpected command '{delta.CommandName}'.";
                return false;
            }

            var beforeHash = replayWorld.ComputeDeterministicStateHash();
            if (string.Equals(beforeHash, delta.DeterministicHash, StringComparison.Ordinal))
            {
                replayFailure = $"Replay hash already equals delta hash before apply at sequence {delta.SequenceId}.";
                return false;
            }

            var replayResult = replayWorld.Execute(command);
            if (!replayResult.Success)
            {
                replayFailure = replayResult.Failure ?? $"Replay apply failed at sequence {delta.SequenceId}.";
                return false;
            }

            var afterHash = replayWorld.ComputeDeterministicStateHash();
            transitionCount++;
            if (!string.Equals(afterHash, delta.DeterministicHash, StringComparison.Ordinal))
            {
                replayFailure = $"Deterministic hash mismatch at sequence {delta.SequenceId}.";
                return false;
            }

            return true;
        }, replayWorld.ComputeDeterministicStateHash);

        if (!replayReport.Success)
        {
            return new ValidationReport(false, replayFailure ?? replayReport.FailureReason, transitionCount, replayReport.FinalHash);
        }

        if (!string.Equals(replayReport.FinalHash, expectedHash, StringComparison.Ordinal))
        {
            return new ValidationReport(false, "Final replay hash mismatch.", transitionCount, replayReport.FinalHash);
        }

        return new ValidationReport(
            true,
            null,
            transitionCount,
            replayReport.FinalHash);
    }

    public static ValidationReport RunAsyncStreamingScenario()
    {
        TaskManager.Start(targetFps: 120);
        try
        {
            var catalog = new Dictionary<string, BiomeAssetDefinition>(StringComparer.Ordinal)
            {
                ["Plains"] = new()
                {
                    Name = "Plains",
                    Category = "Temperate",
                    Material = "grass",
                    MacroGridSize = 64,
                    BiomeRegionWorldSize = 128,
                    TemplateScatterCount = 0,
                    SymbolHeights = new Dictionary<string, float>(StringComparer.Ordinal)
                    {
                        ["0"] = 8f, ["."] = 8f, ["1"] = 8f, ["2"] = 8f, ["3"] = 8f,
                    },
                    Terrain = new BiomeTerrainProfile
                    {
                        BaseHeight = 8f, Relief = 0f, Frequency = 0.002f, Octaves = 1,
                        Persistence = 0.5f, Lacunarity = 2f, RidgeStrength = 0f,
                        TerraceSteps = 0, FeatureWidth = 64f, Roughness = 0f, RidgeSharpness = 0f,
                    },
                    Rules = [],
                },
            };
            var provider = new RegionGridBiomeProvider(["Plains"], regionSize: 128, seed: 1337);

            var streamer = new OctreeChunkStreamer
            {
                ChunkResolution = 4,
                CellSize = 1f,
                LoadRadius = 1,
                MinStreamChunkY = 0,
                MaxStreamChunkY = 3,
                FocusPosition = new Vector3(0f, 8f, 0f),
                BiomeProvider = provider,
                MaxConcurrentGenerationTasks = 2,
            };
            streamer.ConfigureStreamingWorld(catalog, new TemplateCatalog(), 1337, chunkDepth: 2);

            for (int i = 0; i < 400; i++)
            {
                streamer.Update(0.016f);
                if (streamer.GetStreamingSnapshot().Any(static c => c.State == ChunkLifecycleState.Active))
                    break;
                Thread.Sleep(5);
            }

            var state = streamer.GetStreamingSnapshot();
            int transitions = state.Sum(static c => c.StateTransitions.Count);
            bool hasActiveChunk = state.Any(static c => c.State == ChunkLifecycleState.Active);
            bool success = transitions > 0 && hasActiveChunk;
            string? reason = success ? null : (!hasActiveChunk ? "No chunk reached Active state." : "No transitions recorded.");
            return new ValidationReport(success, reason, transitions, string.Empty);
        }
        finally
        {
            TaskManager.Stop();
        }
    }
}

