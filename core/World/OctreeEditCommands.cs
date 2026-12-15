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

public interface IOctreeEditCommand
{
    string Name { get; }

    /// <summary>Root-relative path of the node this command modifies; used for incremental snapshot refresh.</summary>
    OctreeNodePath Path { get; }

    OctreeEditCommandResult Apply(EditableOctreeWorld world);
}

public sealed record OctreeEditCommandResult(
    bool Success,
    string? Failure,
    IOctreeEditCommand? Inverse,
    string? StateHashAfter);

public sealed class RestoreNodeSnapshotCommand : IOctreeEditCommand
{
    public string Name => nameof(RestoreNodeSnapshotCommand);
    public OctreeNodePath Path { get; }
    public EditableOctreeNode Snapshot { get; }

    public RestoreNodeSnapshotCommand(OctreeNodePath path, EditableOctreeNode snapshot)
    {
        Path = path;
        Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        var before = world.SnapshotNodeOrThrow(Path);
        if (!world.TryRestoreNode(Path, Snapshot.CloneDeep(), out var failure))
            return new OctreeEditCommandResult(false, failure, null, null);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class SubdivideNodeCommand : IOctreeEditCommand
{
    public string Name => nameof(SubdivideNodeCommand);
    public OctreeNodePath Path { get; }

    public SubdivideNodeCommand(OctreeNodePath path)
    {
        Path = path;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);

        if (node.IsInternal)
            return new OctreeEditCommandResult(false, "Node is already internal.", null, null);

        var before = node.CloneDeep();
        node.Subdivide();

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class MergeNodeCommand : IOctreeEditCommand
{
    public string Name => nameof(MergeNodeCommand);
    public OctreeNodePath Path { get; }

    public MergeNodeCommand(OctreeNodePath path)
    {
        Path = path;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);

        if (!node.IsInternal)
            return new OctreeEditCommandResult(false, "Node is already a leaf.", null, null);

        var before = node.CloneDeep();
        if (!node.TryMergeUniformChildren())
            return new OctreeEditCommandResult(false, "Merge requires 8 undeformed leaf children with identical payloads.", null, null);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class SetLeafStateCommand : IOctreeEditCommand
{
    public string Name => nameof(SetLeafStateCommand);
    public OctreeNodePath Path { get; }
    public OctreeCellState State { get; }

    public SetLeafStateCommand(OctreeNodePath path, OctreeCellState state)
    {
        Path = path;
        State = state;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);

        var before = node.CloneDeep();
        node.ForceLeafState(State);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class PushPullFaceCommand : IOctreeEditCommand
{
    public string Name => nameof(PushPullFaceCommand);
    public OctreeNodePath Path { get; }
    public OctreeFace Face { get; }
    public float Delta { get; }

    public PushPullFaceCommand(OctreeNodePath path, OctreeFace face, float delta)
    {
        Path = path;
        Face = face;
        Delta = delta;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);
        if (node.IsInternal)
            return new OctreeEditCommandResult(false, "Face push/pull requires a leaf node.", null, null);

        var before = node.CloneDeep();
        node.AddFaceOffset(Face, Delta);
        world.SnapFaceToWorldGrid(Path, node, Face);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class CornerDisplacementCommand : IOctreeEditCommand
{
    public string Name => nameof(CornerDisplacementCommand);
    public OctreeNodePath Path { get; }
    public OctreeCorner Corner { get; }
    public Vector3 Delta { get; }

    public CornerDisplacementCommand(OctreeNodePath path, OctreeCorner corner, Vector3 delta)
    {
        Path = path;
        Corner = corner;
        Delta = delta;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);
        if (node.IsInternal)
            return new OctreeEditCommandResult(false, "Corner displacement requires a leaf node.", null, null);

        var before = node.CloneDeep();
        node.AddCornerDisplacement(Corner, Delta);
        world.SnapCornerToWorldGrid(Path, node, Corner);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class SetFaceMaterialCommand : IOctreeEditCommand
{
    public string Name => nameof(SetFaceMaterialCommand);
    public OctreeNodePath Path { get; }
    public OctreeFace Face { get; }
    public string? MaterialId { get; }
    private readonly bool _storedValue;

    public SetFaceMaterialCommand(OctreeNodePath path, OctreeFace face, string? materialId)
        : this(path, face, materialId, storedValue: false)
    {
    }

    internal SetFaceMaterialCommand(OctreeNodePath path, OctreeFace face, string? materialId, bool storedValue)
    {
        Path = path;
        Face = face;
        MaterialId = materialId;
        _storedValue = storedValue;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);
        if (node.IsInternal)
            return new OctreeEditCommandResult(false, "Per-face material assignment requires a leaf node.", null, null);

        var before = node.CloneDeep();
        if (_storedValue)
            node.SetStoredFaceMaterial(Face, MaterialId);
        else
            node.SetFaceMaterial(Face, MaterialId);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class SetBlockLayersCommand : IOctreeEditCommand
{
    public string Name => nameof(SetBlockLayersCommand);
    public OctreeNodePath Path { get; }
    public string? BlockId { get; }
    public string? ResourceId { get; }
    public string? CoverId { get; }
    public string? EffectId { get; }
    public byte FluidLevel { get; }
    public string? SubmergedFluidId { get; }

    public SetBlockLayersCommand(
        OctreeNodePath path,
        string? blockId,
        string? resourceId = null,
        string? coverId = null,
        string? effectId = null,
        byte fluidLevel = 0,
        string? submergedFluidId = null)
    {
        Path = path;
        BlockId = blockId;
        ResourceId = resourceId;
        CoverId = coverId;
        EffectId = effectId;
        FluidLevel = fluidLevel;
        SubmergedFluidId = submergedFluidId;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);
        if (node.IsInternal)
            return new OctreeEditCommandResult(false, "Block layer assignment requires a leaf node.", null, null);

        var before = node.CloneDeep();
        node.SetLayeredState(BlockId, ResourceId, CoverId, EffectId, FluidLevel, SubmergedFluidId);
        if (!string.IsNullOrWhiteSpace(BlockId))
        {
            for (int f = 0; f < 6; f++)
                node.SetStoredFaceMaterial((OctreeFace)f, BlockId);
        }

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class SetCoverCommand : IOctreeEditCommand
{
    public string Name => nameof(SetCoverCommand);
    public OctreeNodePath Path { get; }
    public string? CoverId { get; }

    public SetCoverCommand(OctreeNodePath path, string? coverId)
    {
        Path = path;
        CoverId = coverId;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);
        if (node.IsInternal)
            return new OctreeEditCommandResult(false, "Cover assignment requires a leaf node.", null, null);

        var before = node.CloneDeep();
        node.SetCoverId(CoverId);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class SetResourceCommand : IOctreeEditCommand
{
    public string Name => nameof(SetResourceCommand);
    public OctreeNodePath Path { get; }
    public string? ResourceId { get; }

    public SetResourceCommand(OctreeNodePath path, string? resourceId)
    {
        Path = path;
        ResourceId = resourceId;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);
        if (node.IsInternal)
            return new OctreeEditCommandResult(false, "Resource assignment requires a leaf node.", null, null);

        var before = node.CloneDeep();
        node.SetResourceId(ResourceId);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}

public sealed class SetEffectCommand : IOctreeEditCommand
{
    public string Name => nameof(SetEffectCommand);
    public OctreeNodePath Path { get; }
    public string? EffectId { get; }

    public SetEffectCommand(OctreeNodePath path, string? effectId)
    {
        Path = path;
        EffectId = effectId;
    }

    public OctreeEditCommandResult Apply(EditableOctreeWorld world)
    {
        if (!world.TryGetNode(Path, out var node, out var failure) || node is null)
            return new OctreeEditCommandResult(false, failure, null, null);
        if (node.IsInternal)
            return new OctreeEditCommandResult(false, "Effect assignment requires a leaf node.", null, null);

        var before = node.CloneDeep();
        node.SetEffectId(EffectId);

        return new OctreeEditCommandResult(true, null, new RestoreNodeSnapshotCommand(Path, before), world.ComputeDeterministicStateHash());
    }
}
