using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.Persistence;

/// <summary>
/// A participating neighbor, or an absent neighbor when <see cref="ContentHash"/> is null.
/// Offset identifies its slot relative to the target; present neighbors also carry their actual
/// region and seam quality. Region and outside-world status also matter for absent neighbors;
/// an absent neighbor's quality is ignored.
/// </summary>
public readonly record struct TerrainIdentityNeighbor(
    OctreeChunkCoord Offset, string? ContentHash, MeshRegion Region, RenderQuality SeamQuality,
    bool IsOutsideWorld = false);

/// <summary>All quantizer policy inputs; level is part of <see cref="RenderQuality"/>.</summary>
public readonly record struct TerrainIdentityQuantization(
    double BaseErrorFraction, double RelativeErrorCap, double MaterialDominanceThreshold, int LateralResolution)
{
    public static TerrainIdentityQuantization FromOptions(OctreeQuantizationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(options.BaseErrorFraction, options.RelativeErrorCap,
            options.MaterialDominanceThreshold, options.LateralResolution);
    }
}

/// <summary>
/// Versioned, graphics-independent SHA-256 identities for persistent terrain products.
/// Call on a stable snapshot (or otherwise synchronize against edits); these methods do not lock
/// the tree or perform graphics or file I/O. Tree identity preserves structure rather than
/// canonicalizing semantically equivalent subdivisions. Only leaf payloads are meaningful, as in
/// OctreeBinaryCodec. Strings are ordinal UTF-8 and floating point values use their exact bit patterns.
/// </summary>
public static class TerrainPersistentIdentity
{
    /// <summary>Builds a persistent foliage key by delegating to <see cref="FoliagePersistentIdentity"/>.</summary>
    public static string BuildFoliageKey(IReadOnlyList<FoliageRegion> regions, Vector3 origin, int densityBucket,
        int seed, string foliageContentFingerprint, string algorithmVersion = "v1")
        => FoliagePersistentIdentity.BuildKey(regions, origin, densityBucket, seed, foliageContentFingerprint, algorithmVersion);

    /// <summary>Hashes all actual octree leaf content and child ordering, independent of runtime stamps.</summary>
    public static string HashOctree(EditableOctreeNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return Hash(writer =>
        {
            writer.Write("LunarRay.OctreeContent.v1");
            WriteNode(writer, root);
        });
    }

    /// <summary>
    /// Hashes the immutable captured snapshot used by the mesher, including resolved block
    /// properties and derived occupancy and bounds. Prefer this to hashing a mutable world on a
    /// worker. Region is included because snapshot coordinates and bounds depend on its size.
    /// Content consulted after capture still requires an accurate content fingerprint in BuildKey.
    /// </summary>
    public static string HashSnapshot(SurfaceOctree snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Hash(writer =>
        {
            writer.Write("LunarRay.SurfaceOctree.v1");
            WriteRegion(writer, snapshot.Region);
            WriteSnapshotNode(writer, snapshot.Root);
        });
    }

    /// <summary>
    /// Builds a persistent surface key. Supply every meshing neighbor slot in a consistent order
    /// (including absent slots); the order and offsets are significant. Hashes must be lowercase or
    /// uppercase SHA-256 hex; they are normalized before encoding. The caller must fingerprint all
    /// content definitions consulted by meshing and quantization and bump mesherVersion whenever
    /// algorithms or any otherwise unrepresented inputs change. This does not cover foliage.
    /// </summary>
    public static string BuildKey(OctreeChunkCoord coordinate, MeshRegion region, string sourceHash,
        IReadOnlyList<TerrainIdentityNeighbor> neighbors, RenderQuality quality, bool smoothNormals,
        bool streamed, string contentFingerprint, string mesherVersion, TerrainIdentityQuantization quantization)
    {
        ArgumentNullException.ThrowIfNull(neighbors);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(mesherVersion);
        return Hash(writer =>
        {
            writer.Write("LunarRay.TerrainSurfaceKey.v1");
            WriteCoord(writer, coordinate);
            WriteRegion(writer, region);
            WriteHash(writer, sourceHash);
            writer.Write(neighbors.Count);
            foreach (var neighbor in neighbors)
            {
                WriteCoord(writer, neighbor.Offset);
                WriteRegion(writer, neighbor.Region);
                writer.Write(neighbor.IsOutsideWorld);
                writer.Write(neighbor.ContentHash is not null);
                if (neighbor.ContentHash is not null)
                {
                    WriteHash(writer, neighbor.ContentHash);
                    WriteQuality(writer, neighbor.SeamQuality);
                }
            }
            WriteQuality(writer, quality);
            writer.Write(smoothNormals);
            writer.Write(streamed);
            writer.Write(contentFingerprint);
            writer.Write(mesherVersion);
            writer.Write(quantization.BaseErrorFraction);
            writer.Write(quantization.RelativeErrorCap);
            writer.Write(quantization.MaterialDominanceThreshold);
            writer.Write(quantization.LateralResolution);
        });
    }

    private static string Hash(Action<BinaryWriter> write)
    {
        using var sha = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true))
            write(writer);
        stream.FlushFinalBlock();
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static void WriteNode(BinaryWriter writer, EditableOctreeNode node)
    {
        writer.Write((byte)node.Kind);
        if (node.IsInternal)
        {
            for (byte i = 0; i < 8; i++)
                WriteNode(writer, node.GetChildOrThrow(i));
            return;
        }
        WriteNullableString(writer, node.BlockId);
        WriteNullableString(writer, node.ResourceId);
        WriteNullableString(writer, node.CoverId);
        WriteNullableString(writer, node.EffectId);
        writer.Write(node.FluidLevel);
        WriteNullableString(writer, node.SubmergedFluidId);
        for (int i = 0; i < 6; i++)
        {
            writer.Write(node.GetFaceOffset((OctreeFace)i));
            WriteNullableString(writer, node.GetStoredFaceMaterial((OctreeFace)i));
        }
        for (int i = 0; i < 8; i++)
            WriteVector(writer, node.GetCornerDisplacement((OctreeCorner)i));
    }

    private static void WriteSnapshotNode(BinaryWriter writer, SurfaceOctree.Node node)
    {
        WriteVector(writer, node.Min);
        writer.Write(node.Size);
        WriteVector(writer, node.Bounds.Min);
        WriteVector(writer, node.Bounds.Max);
        writer.Write(node.FullOpaque);
        writer.Write(node.Empty);
        writer.Write(node.Children is not null);
        if (node.Children is { } children)
        {
            foreach (var child in children)
                WriteSnapshotNode(writer, child);
            return;
        }
        writer.Write(node.Leaf is not null);
        if (node.Leaf is { } leaf)
        {
            WriteNode(writer, leaf.Data);
            writer.Write((int)leaf.Block.Opacity);
            writer.Write(leaf.Block.IsFluid);
            WriteVector(writer, leaf.Center);
        }
    }

    private static void WriteNullableString(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null) writer.Write(value);
    }

    private static void WriteHash(BinaryWriter writer, string hash)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (hash.Length != 64)
            throw new ArgumentException("Expected a SHA-256 hex digest.", nameof(hash));
        byte[] bytes;
        try { bytes = Convert.FromHexString(hash); }
        catch (FormatException error) { throw new ArgumentException("Expected a SHA-256 hex digest.", nameof(hash), error); }
        writer.Write(bytes);
    }

    private static void WriteCoord(BinaryWriter writer, OctreeChunkCoord coord)
    {
        writer.Write(coord.X);
        writer.Write(coord.Y);
        writer.Write(coord.Z);
    }

    private static void WriteRegion(BinaryWriter writer, MeshRegion region)
    {
        WriteVector(writer, region.Origin);
        writer.Write(region.Size);
    }

    private static void WriteVector(BinaryWriter writer, Vector3 vector)
    {
        writer.Write(vector.X);
        writer.Write(vector.Y);
        writer.Write(vector.Z);
    }

    private static void WriteQuality(BinaryWriter writer, RenderQuality quality)
    {
        writer.Write(quality.QuantizationLevel);
        writer.Write(quality.TessellationScale);
    }
}
