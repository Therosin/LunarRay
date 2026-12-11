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

    /// <summary>
    /// Order-independent fingerprint of the resident observation. Callers that already enumerate
    /// their chunk set can compute this once and let the render scheduler skip an extra pass.
    /// </summary>
    internal static long Fingerprint(IReadOnlyList<TerrainReadChunk> resident)
    {
        long hash = 0;
        for (int i = 0; i < resident.Count; i++)
        {
            var chunk = resident[i];
            long value = (chunk.Revision + 1) * unchecked((long)0x9E3779B97F4A7C15UL);
            value ^= (long)chunk.Coord.X * 73856093L;
            value ^= (long)chunk.Coord.Y * 19349663L;
            value ^= (long)chunk.Coord.Z * 83492791L;
            value ^= RuntimeHelpers.GetHashCode(chunk.World) * 2654435761L;
            hash ^= value;
        }
        return hash ^ ((long)resident.Count << 40);
    }
}
