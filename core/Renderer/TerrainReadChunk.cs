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
    /// <remarks>
    /// Additive, not XOR. An XOR fold cancels whenever two chunks move by the same delta (two edits
    /// landing in one frame both bumping revision), leaving a real change undetected; the sum of a
    /// fully avalanched per-chunk hash cannot cancel that way because each chunk's contribution
    /// depends on its coord and world, so equal revision deltas still move the total.
    /// </remarks>
    internal static long Fingerprint(IReadOnlyList<TerrainReadChunk> resident)
    {
        ulong sum = 0;
        for (int i = 0; i < resident.Count; i++)
        {
            var chunk = resident[i];
            ulong value = unchecked((ulong)(uint)chunk.Coord.X * 0x9E3779B97F4A7C15UL);
            value ^= unchecked((ulong)(uint)chunk.Coord.Y * 0xC2B2AE3D27D4EB4FUL);
            value ^= unchecked((ulong)(uint)chunk.Coord.Z * 0x165667B19E3779F9UL);
            value ^= unchecked((ulong)RuntimeHelpers.GetHashCode(chunk.World) * 0xD6E8FEB86659FD93UL);
            value ^= unchecked((ulong)chunk.Revision * 0xA0761D6478BD642FUL);
            sum += Mix(value);
        }
        return unchecked((long)Mix(sum ^ ((ulong)resident.Count * 0x27D4EB2F165667C5UL)));
    }

    private static ulong Mix(ulong z)
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

/// <summary>A null departure list denotes a full snapshot. Otherwise only changed coordinates
/// are present. Both lists belong to the streamer and are consumed synchronously.</summary>
internal readonly record struct TerrainObservation(IReadOnlyList<TerrainReadChunk> Chunks,
    IReadOnlyList<OctreeChunkCoord>? Departures);
