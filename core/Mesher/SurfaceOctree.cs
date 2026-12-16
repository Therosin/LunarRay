using System.Numerics;
using System.Threading;
using LunarRay.Core.World;

namespace LunarRay.Core.Mesher;

/// <summary>A worker-safe copy and hierarchical occupancy summary. Reuse it across mesh builds.</summary>
public sealed class SurfaceOctree
{
    internal Node Root { get; }
    public MeshRegion Region { get; }

    /// <summary>
    /// Whether this octree and <paramref name="other"/> can influence each other's meshed
    /// geometry: both must hold non-empty cells whose (deformation-inclusive) bounds reach the
    /// other's nominal volume. An empty chunk, or a neighbour whose geometry never reaches the
    /// shared boundary, contributes no occluders and no seam points, so its arrival or departure
    /// can never change this chunk's mesh.
    /// </summary>
    public bool InteractsWith(SurfaceOctree other)
    {
        var shift = other.Region.Origin - Region.Origin;
        var thisBox = Root.Nominal;
        var otherBox = other.Root.Nominal.Shift(shift);
        return ReachesBox(Root, Vector3.Zero, otherBox) && ReachesBox(other.Root, shift, thisBox);
    }

    private static bool ReachesBox(Node node, Vector3 offset, Box box)
    {
        if (node.Empty || !node.Bounds.Shift(offset).Overlaps(box))
            return false;
        if (node.Children is { } children)
        {
            for (int i = 0; i < children.Length; i++)
                if (ReachesBox(children[i], offset, box))
                    return true;
            return false;
        }
        return true;
    }

    public SurfaceOctree(EditableOctreeNode root, MeshRegion region, ISurfaceContent content, CancellationToken cancellation = default)
        : this(root, region, content, null, [Array.Empty<byte>()], cancellation)
    {
    }

    /// <summary>Refresh changed subtrees after an edit. Paths include every modified subtree.</summary>
    public SurfaceOctree Refresh(EditableOctreeNode root, ISurfaceContent content,
        IReadOnlyList<OctreeNodePath> changed, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(changed);
        return changed.Count == 0 ? this : new SurfaceOctree(root, Region, content, Root,
            changed.Select(path => path.Segments.ToArray()).ToArray(), cancellation);
    }

    /// <summary>
    /// Projects this immutable snapshot back into an independent <see cref="EditableOctreeNode"/> tree so
    /// the octree quantizer can derive a lower-detail snapshot on a worker thread. Leaves are cloned so
    /// the quantizer never aliases a snapshot that other workers may be reading.
    /// </summary>
    internal EditableOctreeNode ExportEditableRoot()
    {
        return Export(Root);

        static EditableOctreeNode Export(Node node)
        {
            if (node.Children is { } children)
            {
                var branches = new EditableOctreeNode[children.Length];
                for (int i = 0; i < children.Length; i++)
                    branches[i] = Export(children[i]);
                return EditableOctreeNode.CreateGeneratedBranch(branches);
            }
            return node.Leaf is { } leaf ? leaf.Data.CloneDeep() : new EditableOctreeNode(OctreeCellState.Empty);
        }
    }

    /// <summary>
    /// Adopts a freshly quantized tree owned by the caller (no other references) and builds the
    /// snapshot without cloning leaf payloads again. The caller must never mutate the tree after.
    /// </summary>
    internal static SurfaceOctree Adopt(EditableOctreeNode ownedRoot, MeshRegion region,
        ISurfaceContent content, CancellationToken cancellation = default)
        => new(ownedRoot, region, content, null, [Array.Empty<byte>()], cancellation, adoptLeaves: true);

    private SurfaceOctree(EditableOctreeNode root, MeshRegion region, ISurfaceContent content, Node? previous,
        byte[][] changed, CancellationToken cancellation, bool adoptLeaves = false)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(content);
        if (!float.IsFinite(region.Size) || region.Size <= 0 || !Finite(region.Origin))
            throw new ArgumentOutOfRangeException(nameof(region));
        Region = region;
        Root = Capture(root, Vector3.Zero, region.Size, "root", previous, changed, 0);

        Node Capture(EditableOctreeNode source, Vector3 min, float size, string path, Node? old, byte[][] edits, int depth)
        {
            cancellation.ThrowIfCancellationRequested();
            if (old is not null && edits.Length == 0)
                return old;
            if (source.IsInternal)
            {
                var children = new Node[8];
                bool replaceSubtree = old?.Children is null;
                if (!replaceSubtree)
                    for (int e = 0; e < edits.Length; e++)
                        if (edits[e].Length <= depth)
                        {
                            replaceSubtree = true;
                            break;
                        }
                for (int i = 0; i < children.Length; i++)
                {
                    float half = size / 2;
                    var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
                    byte[][] affected;
                    if (replaceSubtree)
                        affected = [];
                    else
                    {
                        int count = 0;
                        for (int e = 0; e < edits.Length; e++)
                            if (edits[e][depth] == i)
                                count++;
                        affected = new byte[count][];
                        for (int e = 0, w = 0; e < edits.Length; e++)
                            if (edits[e][depth] == i)
                                affected[w++] = edits[e];
                    }
                    children[i] = Capture(source.GetChildOrThrow((byte)i), min + offset, half, $"{path}/{i}",
                        replaceSubtree ? null : old!.Children![i], affected, depth + 1);
                }
                var bounds = children[0].Bounds;
                bool fullOpaque = children[0].FullOpaque;
                bool empty = children[0].Empty;
                for (int i = 1; i < children.Length; i++)
                {
                    bounds = Box.Union(bounds, children[i].Bounds);
                    fullOpaque &= children[i].FullOpaque;
                    empty &= children[i].Empty;
                }
                return new Node(min, size, bounds, null, children, fullOpaque, empty);
            }

            var box = new Box(min, min + new Vector3(size));
            if (source.LeafState == OctreeCellState.Empty)
                return new Node(min, size, box, null, null, false, true);

            var copy = adoptLeaves ? source : new EditableOctreeNode(OctreeCellState.Solid);
            if (!adoptLeaves)
                copy.CopyLeafPayloadFrom(source);
            var block = content.Block(copy.BlockId);
            var center = min + new Vector3(size / 2);
            if (copy.HasAnyGeometryDeformation && !block.IsFluid)
            {
                center = Vector3.Zero;
                for (int i = 0; i < 8; i++)
                {
                    var point = OctreeCellGeometry.Corner(copy, min, size, (OctreeCorner)i);
                    if (!Finite(point))
                        throw new ArgumentException($"Nonfinite octree geometry at {path}.", nameof(root));
                    box = Box.Union(box, new Box(point, point));
                    center += point / 8;
                }
            }

            return new Node(min, size, box, new Leaf(copy, block, center, min, size, path), null,
                !copy.HasAnyGeometryDeformation && !block.IsFluid && block.Opacity == SurfaceOpacity.Opaque, false);
        }
    }

    internal static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    internal sealed record Node(Vector3 Min, float Size, Box Bounds, Leaf? Leaf, Node[]? Children, bool FullOpaque, bool Empty)
    {
        internal Box Nominal => new(Min, Min + new Vector3(Size));
    }

    /// <summary>
    /// A copied leaf. Face patches and fold validation are deferred to first use on the
    /// mesh worker (initialised once, thread-safe) so snapshot creation stays cheap on the
    /// owner thread. Bounds stay eager on <see cref="Node"/>.
    /// </summary>
    internal sealed class Leaf
    {
        private readonly EditableOctreeNode _data;
        private readonly BlockSurface _block;
        private readonly Vector3 _center;
        private readonly Vector3 _min;
        private readonly float _size;
        private readonly string _path;
        private OctreeCellGeometry.SurfacePatch[]? _patches;
        private bool _initialized;
        private object? _lock;

        internal Leaf(EditableOctreeNode data, BlockSurface block, Vector3 center, Vector3 min, float size, string path)
        {
            _data = data;
            _block = block;
            _center = center;
            _min = min;
            _size = size;
            _path = path;
        }

        internal EditableOctreeNode Data => _data;
        internal BlockSurface Block => _block;
        internal Vector3 Center => _center;

        internal OctreeCellGeometry.SurfacePatch[]? Patches
        {
            get
            {
                if (!_data.HasAnyGeometryDeformation || _block.IsFluid)
                    return null;
                return LazyInitializer.EnsureInitialized(ref _patches, ref _initialized, ref _lock, Build);
            }
        }

        private OctreeCellGeometry.SurfacePatch[] Build()
        {
            var patches = new OctreeCellGeometry.SurfacePatch[6];
            for (int f = 0; f < patches.Length; f++)
                patches[f] = OctreeCellGeometry.Face(_data, _min, _size, (OctreeFace)f);
            if (OctreeCellGeometry.IsVerticalCell(patches[0], patches[1]))
            {
                var top = patches[0];
                var bottom = patches[1];
                if (top.A.Y < bottom.A.Y || top.B.Y < bottom.D.Y || top.C.Y < bottom.C.Y || top.D.Y < bottom.B.Y)
                    throw new ArgumentException($"Crossed heightfield surfaces at {_path}.");
            }
            else
            {
                for (int f = 0; f < patches.Length; f++)
                {
                    var patch = patches[f];
                    for (int u = 0; u <= 2; u++)
                    for (int v = 0; v <= 2; v++)
                    {
                        float s = u / 2f, t = v / 2f;
                        var normal = patch.Normal(s, t);
                        if (Vector3.Dot(normal, patch.Point(s, t) - _center) < -1e-9f * _size * _size * _size)
                            throw new ArgumentException($"Folded or non-star-shaped octree surface at {_path}, face {(OctreeFace)f}.");
                    }
                }
            }
            return patches;
        }
    }

    internal readonly record struct Box(Vector3 Min, Vector3 Max)
    {
        internal static Box Union(Box a, Box b) => new(Vector3.Min(a.Min, b.Min), Vector3.Max(a.Max, b.Max));
        internal Box Shift(Vector3 delta) => new(Min + delta, Max + delta);
        internal bool Overlaps(Box other) => Min.X <= other.Max.X && Max.X >= other.Min.X
            && Min.Y <= other.Max.Y && Max.Y >= other.Min.Y && Min.Z <= other.Max.Z && Max.Z >= other.Min.Z;
        internal bool OverlapsInterior(Box other) => Min.X < other.Max.X && Max.X > other.Min.X
            && Min.Y < other.Max.Y && Max.Y > other.Min.Y && Min.Z < other.Max.Z && Max.Z > other.Min.Z;
        internal static Box Around(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
        {
            var low = Vector3.Min(Vector3.Min(a, b), Vector3.Min(c, d));
            var high = Vector3.Max(Vector3.Max(a, b), Vector3.Max(c, d));
            return new Box(low, high);
        }
        internal static Box Around(ReadOnlySpan<Vector3> vertices)
        {
            var low = vertices[0];
            var high = low;
            for (int i = 1; i < vertices.Length; i++)
            {
                low = Vector3.Min(low, vertices[i]);
                high = Vector3.Max(high, vertices[i]);
            }
            return new Box(low, high);
        }
        internal static Box Around(IReadOnlyList<Vector3> vertices)
        {
            var low = vertices[0];
            var high = low;
            for (int i = 1; i < vertices.Count; i++)
            {
                low = Vector3.Min(low, vertices[i]);
                high = Vector3.Max(high, vertices[i]);
            }
            return new Box(low, high);
        }
    }
}
