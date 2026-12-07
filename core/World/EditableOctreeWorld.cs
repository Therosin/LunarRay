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
using System.Text;

namespace LunarRay.Core.World;

public enum OctreeNodeKind
{
    Empty = 0,
    Solid = 1,
    Internal = 2,
}

public enum OctreeCellState
{
    Empty = 0,
    Solid = 1,
}

public enum OctreeFace
{
    Top = 0,
    Bottom = 1,
    Left = 2,
    Right = 3,
    Front = 4,
    Back = 5,
}

public enum OctreeCorner
{
    TopLeftFront = 0,
    TopRightFront = 1,
    BottomLeftFront = 2,
    BottomRightFront = 3,
    TopLeftBack = 4,
    TopRightBack = 5,
    BottomLeftBack = 6,
    BottomRightBack = 7,
}

public readonly struct OctreeNodePath : IEquatable<OctreeNodePath>
{
    private readonly byte[] _segments;

    public static OctreeNodePath Root { get; } = new(Array.Empty<byte>());

    public ReadOnlySpan<byte> Segments => _segments;
    public int Depth => _segments.Length;

    public OctreeNodePath(IEnumerable<byte> segments)
    {
        _segments = segments?.ToArray() ?? throw new ArgumentNullException(nameof(segments));
        for (int i = 0; i < _segments.Length; i++)
        {
            if (_segments[i] > 7)
                throw new ArgumentOutOfRangeException(nameof(segments), "Octree child indices must be in [0..7].");
        }
    }

    public static OctreeNodePath Parse(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || string.Equals(path, "root", StringComparison.OrdinalIgnoreCase))
            return Root;

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var seg = new byte[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!byte.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out byte index) || index > 7)
                throw new FormatException($"Invalid octree segment '{parts[i]}'.");
            seg[i] = index;
        }

        return new OctreeNodePath(seg);
    }

    public override string ToString() => _segments.Length == 0 ? "root" : string.Join('/', _segments);

    public bool Equals(OctreeNodePath other)
    {
        if (_segments.Length != other._segments.Length)
            return false;

        for (int i = 0; i < _segments.Length; i++)
        {
            if (_segments[i] != other._segments[i])
                return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is OctreeNodePath other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            int h = 17;
            for (int i = 0; i < _segments.Length; i++)
                h = (h * 31) + _segments[i];
            return h;
        }
    }
}

public sealed class EditableOctreeNode
{
    // Lazily allocated on first non-default write: 99% of octree nodes (air, internal branches,
    // fluids, un-sculpted blocks) have zero offsets/displacements/face overrides, cutting octree
    // memory footprint and CloneDeep() allocations by ~75%.
    private float[]? _faceOffsets;
    private Vector3[]? _cornerDisplacements;
    private string?[]? _faceMaterials;
    private EditableOctreeNode[]? _children;

    public OctreeNodeKind Kind { get; private set; }
    public bool IsInternal => Kind == OctreeNodeKind.Internal;
    public bool IsLeaf => !IsInternal;

    // Orthogonal voxel content layers: Block (base) + Resource (ores/branches) + Cover (grass/snow) + Effect (wet/crack) + FluidLevel + SubmergedFluidId
    public string? BlockId { get; private set; }
    public string? ResourceId { get; private set; }
    public string? CoverId { get; private set; }
    public string? EffectId { get; private set; }
    public byte FluidLevel { get; private set; } // 0 = full/source (or non-fluid), 1..7 = flowing fluid level
    public string? SubmergedFluidId { get; private set; } // Non-null when a sloped/partial solid leaf is waterlogged/submerged in a fluid

    public bool HasLayeredState => BlockId is not null || ResourceId is not null || CoverId is not null || EffectId is not null || FluidLevel != 0 || SubmergedFluidId is not null;

    public EditableOctreeNode(OctreeCellState state)
    {
        Kind = state == OctreeCellState.Solid ? OctreeNodeKind.Solid : OctreeNodeKind.Empty;
    }

    public OctreeCellState LeafState => Kind == OctreeNodeKind.Solid ? OctreeCellState.Solid : OctreeCellState.Empty;

    public EditableOctreeNode CloneDeep()
    {
        var clone = new EditableOctreeNode(LeafState);
        clone.Kind = Kind;

        if (_faceOffsets is not null)
        {
            clone._faceOffsets = new float[6];
            Array.Copy(_faceOffsets, clone._faceOffsets, 6);
        }
        if (_cornerDisplacements is not null)
        {
            clone._cornerDisplacements = new Vector3[8];
            Array.Copy(_cornerDisplacements, clone._cornerDisplacements, 8);
        }
        if (_faceMaterials is not null)
        {
            clone._faceMaterials = new string?[6];
            Array.Copy(_faceMaterials, clone._faceMaterials, 6);
        }
        clone.BlockId = BlockId;
        clone.ResourceId = ResourceId;
        clone.CoverId = CoverId;
        clone.EffectId = EffectId;
        clone.FluidLevel = FluidLevel;
        clone.SubmergedFluidId = SubmergedFluidId;

        if (_children is not null)
        {
            clone._children = new EditableOctreeNode[8];
            for (int i = 0; i < 8; i++)
                clone._children[i] = _children[i].CloneDeep();
        }

        return clone;
    }

    public void OverwriteFrom(EditableOctreeNode source)
        => OverwriteFrom(source, takeChildren: false);

    internal void AdoptGeneratedTree(EditableOctreeNode source)
        => OverwriteFrom(source, takeChildren: true);

    internal static EditableOctreeNode CreateGeneratedBranch(EditableOctreeNode[] children)
        => new(OctreeCellState.Empty) { Kind = OctreeNodeKind.Internal, _children = children };

    private void OverwriteFrom(EditableOctreeNode source, bool takeChildren)
    {
        Kind = source.Kind;
        CopyLeafPayloadFrom(source);

        if (source._children is null || takeChildren)
        {
            _children = source._children;
            return;
        }

        _children = new EditableOctreeNode[8];
        for (int i = 0; i < 8; i++)
            _children[i] = source._children[i].CloneDeep();
    }

    public EditableOctreeNode GetChildOrThrow(byte childIndex)
    {
        if (!IsInternal || _children is null)
            throw new InvalidOperationException("Node is not internal.");
        return _children[childIndex];
    }

    public void Subdivide()
    {
        if (IsInternal)
            return;

        var state = LeafState;
        _children = new EditableOctreeNode[8];
        for (int i = 0; i < 8; i++)
        {
            var child = new EditableOctreeNode(state);
            child.CopyLeafPayloadFrom(this);
            _children[i] = child;
        }

        Kind = OctreeNodeKind.Internal;
    }

    public bool TryMergeUniformChildren()
    {
        if (!IsInternal || _children is null)
            return false;

        var first = _children[0];
        if (first.IsInternal)
            return false;

        for (int i = 1; i < 8; i++)
        {
            if (_children[i].IsInternal || _children[i].LeafState != first.LeafState)
                return false;
        }

        Kind = first.LeafState == OctreeCellState.Solid ? OctreeNodeKind.Solid : OctreeNodeKind.Empty;
        CopyLeafPayloadFrom(first);
        _children = null;
        return true;
    }

    public void ForceLeafState(OctreeCellState state)
    {
        Kind = state == OctreeCellState.Solid ? OctreeNodeKind.Solid : OctreeNodeKind.Empty;
        _children = null;
        if (state == OctreeCellState.Empty)
        {
            _faceOffsets = null;
            _cornerDisplacements = null;
            _faceMaterials = null;
            BlockId = null;
            ResourceId = null;
            CoverId = null;
            EffectId = null;
            FluidLevel = 0;
            SubmergedFluidId = null;
        }
    }

    public void SetBlockId(string? blockId) => BlockId = string.IsNullOrWhiteSpace(blockId) ? null : blockId.Trim();
    public void SetResourceId(string? resourceId) => ResourceId = string.IsNullOrWhiteSpace(resourceId) ? null : resourceId.Trim();
    public void SetCoverId(string? coverId) => CoverId = string.IsNullOrWhiteSpace(coverId) ? null : coverId.Trim();
    public void SetEffectId(string? effectId) => EffectId = string.IsNullOrWhiteSpace(effectId) ? null : effectId.Trim();
    public void SetFluidLevel(byte level) => FluidLevel = level;
    public void SetSubmergedFluidId(string? fluidId) => SubmergedFluidId = string.IsNullOrWhiteSpace(fluidId) ? null : fluidId.Trim();

    public void SetLayeredState(string? blockId, string? resourceId = null, string? coverId = null, string? effectId = null, byte fluidLevel = 0, string? submergedFluidId = null)
    {
        SetBlockId(blockId);
        SetResourceId(resourceId);
        SetCoverId(coverId);
        SetEffectId(effectId);
        FluidLevel = fluidLevel;
        SetSubmergedFluidId(submergedFluidId);
    }

    public float GetFaceOffset(OctreeFace face) => _faceOffsets is not null ? _faceOffsets[(int)face] : 0f;
    public void AddFaceOffset(OctreeFace face, float delta)
    {
        if (delta == 0f && _faceOffsets is null)
            return;
        _faceOffsets ??= new float[6];
        _faceOffsets[(int)face] += delta;
    }

    public Vector3 GetCornerDisplacement(OctreeCorner corner) => _cornerDisplacements is not null ? _cornerDisplacements[(int)corner] : Vector3.Zero;
    public void AddCornerDisplacement(OctreeCorner corner, Vector3 delta)
    {
        if (delta == Vector3.Zero && _cornerDisplacements is null)
            return;
        _cornerDisplacements ??= new Vector3[8];
        _cornerDisplacements[(int)corner] += delta;
    }

    public string? GetFaceMaterial(OctreeFace face) => _faceMaterials is not null ? _faceMaterials[(int)face] : null;
    public void SetFaceMaterial(OctreeFace face, string? material)
    {
        if (material is null && _faceMaterials is null)
            return;
        _faceMaterials ??= new string?[6];
        _faceMaterials[(int)face] = material;
    }

    public void CopyLeafPayloadFrom(EditableOctreeNode source)
    {
        if (source._faceOffsets is not null)
        {
            _faceOffsets ??= new float[6];
            Array.Copy(source._faceOffsets, _faceOffsets, 6);
        }
        else
        {
            _faceOffsets = null;
        }

        if (source._cornerDisplacements is not null)
        {
            _cornerDisplacements ??= new Vector3[8];
            Array.Copy(source._cornerDisplacements, _cornerDisplacements, 8);
        }
        else
        {
            _cornerDisplacements = null;
        }

        if (source._faceMaterials is not null)
        {
            _faceMaterials ??= new string?[6];
            Array.Copy(source._faceMaterials, _faceMaterials, 6);
        }
        else
        {
            _faceMaterials = null;
        }

        BlockId = source.BlockId;
        ResourceId = source.ResourceId;
        CoverId = source.CoverId;
        EffectId = source.EffectId;
        FluidLevel = source.FluidLevel;
        SubmergedFluidId = source.SubmergedFluidId;
    }

    public bool HasAnyGeometryDeformation
    {
        get
        {
            if (_faceOffsets is not null)
            {
                for (int i = 0; i < 6; i++)
                {
                    if (MathF.Abs(_faceOffsets[i]) > 1e-5f)
                        return true;
                }
            }
            if (_cornerDisplacements is not null)
            {
                for (int i = 0; i < 8; i++)
                {
                    if (_cornerDisplacements[i].LengthSquared() > 1e-8f)
                        return true;
                }
            }
            return false;
        }
    }

    public bool IsFullOpaqueCube => !IsInternal && Kind == OctreeNodeKind.Solid && !HasAnyGeometryDeformation;

    /// <summary>
    /// Returns true if the given face of this solid leaf sits flush on its cell boundary
    /// with no inward offset and no displaced corners on that face (so it fully occludes an adjacent face).
    /// </summary>
    public bool IsFaceFlushOpaque(OctreeFace face)
    {
        if (IsInternal || Kind != OctreeNodeKind.Solid)
            return false;

        if (_faceOffsets is null && _cornerDisplacements is null)
            return true;

        if (_faceOffsets is not null)
        {
            if (_faceOffsets[(int)face] < -1e-5f)
                return false;

            // If any adjacent face is pushed inward, this face shrinks away from the cell border.
            for (int f = 0; f < 6; f++)
            {
                if (f == (int)face) continue;
                if (_faceOffsets[f] < -1e-5f)
                    return false;
            }
        }

        if (_cornerDisplacements is null)
            return true;

        // Check the 4 corners belonging to this face.
        return face switch
        {
            OctreeFace.Top => IsCornerUnmodified(OctreeCorner.TopLeftFront)
                           && IsCornerUnmodified(OctreeCorner.TopRightFront)
                           && IsCornerUnmodified(OctreeCorner.TopLeftBack)
                           && IsCornerUnmodified(OctreeCorner.TopRightBack),
            OctreeFace.Bottom => IsCornerUnmodified(OctreeCorner.BottomLeftFront)
                              && IsCornerUnmodified(OctreeCorner.BottomRightFront)
                              && IsCornerUnmodified(OctreeCorner.BottomLeftBack)
                              && IsCornerUnmodified(OctreeCorner.BottomRightBack),
            OctreeFace.Left => IsCornerUnmodified(OctreeCorner.TopLeftFront)
                            && IsCornerUnmodified(OctreeCorner.BottomLeftFront)
                            && IsCornerUnmodified(OctreeCorner.TopLeftBack)
                            && IsCornerUnmodified(OctreeCorner.BottomLeftBack),
            OctreeFace.Right => IsCornerUnmodified(OctreeCorner.TopRightFront)
                             && IsCornerUnmodified(OctreeCorner.BottomRightFront)
                             && IsCornerUnmodified(OctreeCorner.TopRightBack)
                             && IsCornerUnmodified(OctreeCorner.BottomRightBack),
            OctreeFace.Front => IsCornerUnmodified(OctreeCorner.TopLeftFront)
                             && IsCornerUnmodified(OctreeCorner.TopRightFront)
                             && IsCornerUnmodified(OctreeCorner.BottomLeftFront)
                             && IsCornerUnmodified(OctreeCorner.BottomRightFront),
            OctreeFace.Back => IsCornerUnmodified(OctreeCorner.TopLeftBack)
                            && IsCornerUnmodified(OctreeCorner.TopRightBack)
                            && IsCornerUnmodified(OctreeCorner.BottomLeftBack)
                            && IsCornerUnmodified(OctreeCorner.BottomRightBack),
            _ => false,
        };
    }

    private bool IsCornerUnmodified(OctreeCorner corner)
        => _cornerDisplacements is null || _cornerDisplacements[(int)corner].LengthSquared() <= 1e-8f;

    public bool HasLeafPayloadEqualTo(EditableOctreeNode other)
    {
        if (_faceOffsets is not null || other._faceOffsets is not null)
        {
            for (int i = 0; i < 6; i++)
            {
                float a = _faceOffsets is not null ? _faceOffsets[i] : 0f;
                float b = other._faceOffsets is not null ? other._faceOffsets[i] : 0f;
                if (a != b) return false;
            }
        }

        if (_faceMaterials is not null || other._faceMaterials is not null)
        {
            for (int i = 0; i < 6; i++)
            {
                string? a = _faceMaterials is not null ? _faceMaterials[i] : null;
                string? b = other._faceMaterials is not null ? other._faceMaterials[i] : null;
                if (!string.Equals(a, b, StringComparison.Ordinal)) return false;
            }
        }

        if (_cornerDisplacements is not null || other._cornerDisplacements is not null)
        {
            for (int i = 0; i < 8; i++)
            {
                Vector3 a = _cornerDisplacements is not null ? _cornerDisplacements[i] : Vector3.Zero;
                Vector3 b = other._cornerDisplacements is not null ? other._cornerDisplacements[i] : Vector3.Zero;
                if (a != b) return false;
            }
        }

        return string.Equals(BlockId, other.BlockId, StringComparison.Ordinal)
            && string.Equals(ResourceId, other.ResourceId, StringComparison.Ordinal)
            && string.Equals(CoverId, other.CoverId, StringComparison.Ordinal)
            && string.Equals(EffectId, other.EffectId, StringComparison.Ordinal)
            && FluidLevel == other.FluidLevel
            && string.Equals(SubmergedFluidId, other.SubmergedFluidId, StringComparison.Ordinal);
    }
}

public sealed class EditableOctreeWorld
{
    public EditableOctreeNode Root { get; } = new(OctreeCellState.Empty);

    public EditableOctreeWorld(OctreeCellState rootState = OctreeCellState.Empty)
    {
        Root.ForceLeafState(rootState);
    }

    public OctreeEditCommandResult Execute(IOctreeEditCommand command)
    {
        if (command is null) throw new ArgumentNullException(nameof(command));
        return command.Apply(this);
    }

    public bool TryGetNode(OctreeNodePath path, out EditableOctreeNode? node, out string? failure)
    {
        node = Root;
        failure = null;

        var seg = path.Segments;
        for (int i = 0; i < seg.Length; i++)
        {
            if (!node.IsInternal)
            {
                failure = $"Path '{path}' traverses through a leaf at depth {i}.";
                node = null;
                return false;
            }

            node = node.GetChildOrThrow(seg[i]);
        }

        return true;
    }

    public EditableOctreeNode SnapshotNodeOrThrow(OctreeNodePath path)
    {
        if (!TryGetNode(path, out var node, out var failure) || node is null)
            throw new InvalidOperationException(failure ?? $"Node '{path}' was not found.");

        return node.CloneDeep();
    }

    public bool TryRestoreNode(OctreeNodePath path, EditableOctreeNode snapshot, out string? failure)
    {
        if (snapshot is null) throw new ArgumentNullException(nameof(snapshot));

        if (!TryGetNode(path, out var node, out failure) || node is null)
            return false;

        node.OverwriteFrom(snapshot);
        return true;
    }

    public string ComputeDeterministicStateHash()
    {
        var sb = new StringBuilder(512);
        AppendNodeForHash(Root, sb);

        unchecked
        {
            uint hash = 2166136261;
            for (int i = 0; i < sb.Length; i++)
            {
                hash ^= sb[i];
                hash *= 16777619;
            }

            return hash.ToString("X8", CultureInfo.InvariantCulture);
        }
    }

    private static void AppendNodeForHash(EditableOctreeNode node, StringBuilder sb)
    {
        sb.Append((int)node.Kind).Append('|');

        if (!node.IsInternal)
        {
            for (int i = 0; i < 6; i++)
            {
                var f = node.GetFaceOffset((OctreeFace)i);
                sb.Append(f.ToString("R", CultureInfo.InvariantCulture)).Append(';');
            }

            for (int i = 0; i < 8; i++)
            {
                var c = node.GetCornerDisplacement((OctreeCorner)i);
                sb.Append(c.X.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                  .Append(c.Y.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                  .Append(c.Z.ToString("R", CultureInfo.InvariantCulture)).Append(';');
            }

            for (int i = 0; i < 6; i++)
            {
                sb.Append(node.GetFaceMaterial((OctreeFace)i) ?? "<null>").Append(';');
            }

            if (node.HasLayeredState)
            {
                sb.Append("L:")
                  .Append(node.BlockId ?? string.Empty).Append('|')
                  .Append(node.ResourceId ?? string.Empty).Append('|')
                  .Append(node.CoverId ?? string.Empty).Append('|')
                  .Append(node.EffectId ?? string.Empty).Append('|')
                  .Append(node.FluidLevel.ToString(CultureInfo.InvariantCulture));
                if (node.SubmergedFluidId is not null)
                    sb.Append('|').Append(node.SubmergedFluidId);
                sb.Append(';');
            }

            return;
        }

        for (byte i = 0; i < 8; i++)
            AppendNodeForHash(node.GetChildOrThrow(i), sb);
    }
}
