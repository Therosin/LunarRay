using System.Runtime.CompilerServices;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.Renderer;

/// <summary>A main-thread observation of one resident authoritative chunk.</summary>
/// <remarks>
/// <paramref name="ChangedFromRevision"/> and <paramref name="ChangedPaths"/> describe the edit
/// delta since <paramref name="Revision"/>-1 so the renderer can refresh its snapshot in place
/// instead of copying the whole chunk. They are intentionally excluded from equality: revision
/// alone already captures content changes, and comparing a per-observation path list would make
/// every tick look "changed".
/// </remarks>
internal readonly record struct TerrainReadChunk(
    OctreeChunkCoord Coord, MeshRegion Region, EditableOctreeWorld World, long Revision,
    long ChangedFromRevision = -1, IReadOnlyList<OctreeNodePath>? ChangedPaths = null)
{
    public bool Equals(TerrainReadChunk other)
        => Coord.Equals(other.Coord)
        && Region.Equals(other.Region)
        && ReferenceEquals(World, other.World)
        && Revision == other.Revision;

    public override int GetHashCode()
        => HashCode.Combine(Coord, Region, RuntimeHelpers.GetHashCode(World), Revision);
}
