using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.Mesher;

/// <summary>
/// Versioned, revision-independent stable key for persisted quantized surface snapshots.
/// </summary>
public static class QuantizedSurfaceKey
{
    private static readonly ConditionalWeakTable<SurfaceOctree, Lazy<string>> _sourceHashes = new();

    public static string Build(OctreeChunkCoord coordinate, MeshRegion region, SurfaceOctree source, int level,
        OctreeQuantizationOptions options, string contentFingerprint, string quantizationContentId)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(quantizationContentId);

        string sourceHash = _sourceHashes.GetValue(source, s => new Lazy<string>(() => TerrainPersistentIdentity.HashSnapshot(s))).Value;

        return Hash(writer =>
        {
            // v2 added the quantization-content discriminator. It is part of the tag so products
            // written under v1 (which could alias different quantization policies) are ignored.
            writer.Write("LunarRay.QuantizedSurface.v2");
            writer.Write(coordinate.X);
            writer.Write(coordinate.Y);
            writer.Write(coordinate.Z);
            writer.Write(region.Origin.X);
            writer.Write(region.Origin.Y);
            writer.Write(region.Origin.Z);
            writer.Write(region.Size);
            WriteHash(writer, sourceHash);
            writer.Write(level);
            writer.Write(options.BaseErrorFraction);
            writer.Write(options.RelativeErrorCap);
            writer.Write(options.MaterialDominanceThreshold);
            writer.Write(options.LateralResolution);
            writer.Write(contentFingerprint);
            writer.Write(quantizationContentId);
            writer.Write(QuantizedSurfaceCodec.FormatVersion);
            writer.Write(OctreeBinaryCodec.FormatVersion);
        });
    }

    public static byte[] ToBytes(OctreeChunkCoord coordinate, MeshRegion region, SurfaceOctree source, int level,
        OctreeQuantizationOptions options, string contentFingerprint, string quantizationContentId)
        // The lane tag lets the store report per-product diagnostics; it is part of the key.
        => Encoding.UTF8.GetBytes("Q:" + Build(coordinate, region, source, level, options, contentFingerprint,
            quantizationContentId));

    private static string Hash(Action<BinaryWriter> write)
    {
        using var sha = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), leaveOpen: true))
            write(writer);
        stream.FlushFinalBlock();
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static void WriteHash(BinaryWriter writer, string hash)
    {
        byte[] bytes = Convert.FromHexString(hash);
        writer.Write(bytes);
    }
}
