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

namespace LunarRay.Core.World;

public static class OctreePhase1Validation
{
    public sealed record ValidationReport(
        bool Success,
        string InitialHash,
        string PostEditHash,
        string RoundTripHash,
        string ReplayHash,
        string? FailureReason);

    public static ValidationReport RunDeterminismRoundTripScenario()
    {
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var initialHash = world.ComputeDeterministicStateHash();

        var commands = new IOctreeEditCommand[]
        {
            new SetLeafStateCommand(OctreeNodePath.Root, OctreeCellState.Solid),
            new SubdivideNodeCommand(OctreeNodePath.Root),
            new SetLeafStateCommand(new OctreeNodePath(new byte[] { 0 }), OctreeCellState.Empty),
            new SetLeafStateCommand(new OctreeNodePath(new byte[] { 1 }), OctreeCellState.Empty),
            new PushPullFaceCommand(new OctreeNodePath(new byte[] { 2 }), OctreeFace.Top, 0.5f),
            new CornerDisplacementCommand(new OctreeNodePath(new byte[] { 2 }), OctreeCorner.TopRightFront, new Vector3(0.1f, 0.2f, -0.05f)),
            new SetFaceMaterialCommand(new OctreeNodePath(new byte[] { 2 }), OctreeFace.Front, "stone"),
        };

        var inverseCommands = new List<IOctreeEditCommand>(commands.Length);
        for (int i = 0; i < commands.Length; i++)
        {
            var result = world.Execute(commands[i]);
            if (!result.Success || result.Inverse is null)
            {
                return new ValidationReport(
                    false,
                    initialHash,
                    world.ComputeDeterministicStateHash(),
                    world.ComputeDeterministicStateHash(),
                    string.Empty,
                    result.Failure ?? $"Command '{commands[i].Name}' failed or did not produce an inverse command.");
            }

            inverseCommands.Add(result.Inverse);
        }

        var postEditHash = world.ComputeDeterministicStateHash();

        for (int i = inverseCommands.Count - 1; i >= 0; i--)
        {
            var inverseResult = world.Execute(inverseCommands[i]);
            if (!inverseResult.Success)
            {
                return new ValidationReport(
                    false,
                    initialHash,
                    postEditHash,
                    world.ComputeDeterministicStateHash(),
                    string.Empty,
                    inverseResult.Failure ?? "Inverse command execution failed.");
            }
        }

        var roundTripHash = world.ComputeDeterministicStateHash();

        var replayWorld = new EditableOctreeWorld(OctreeCellState.Empty);
        for (int i = 0; i < commands.Length; i++)
        {
            var replayResult = replayWorld.Execute(commands[i]);
            if (!replayResult.Success)
            {
                return new ValidationReport(
                    false,
                    initialHash,
                    postEditHash,
                    roundTripHash,
                    replayWorld.ComputeDeterministicStateHash(),
                    replayResult.Failure ?? $"Replay command '{commands[i].Name}' failed.");
            }
        }

        var replayHash = replayWorld.ComputeDeterministicStateHash();
        bool success = roundTripHash == initialHash && replayHash == postEditHash;

        return new ValidationReport(
            success,
            initialHash,
            postEditHash,
            roundTripHash,
            replayHash,
            success ? null : "Deterministic hash invariants failed.");
    }
}
