using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using LunarRay.Core.Mesher;

namespace LunarRay.Core.Persistence;

/// <summary>Versioned SHA-256 identity for persistent foliage products.</summary>
public static class FoliagePersistentIdentity
{
    public static string BuildKey(IReadOnlyList<FoliageRegion> regions, Vector3 origin, int densityBucket,
        int seed, string foliageContentFingerprint, string algorithmVersion = "v1")
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentException.ThrowIfNullOrWhiteSpace(foliageContentFingerprint);
        ArgumentException.ThrowIfNullOrWhiteSpace(algorithmVersion);
        if (densityBucket < 0)
            throw new ArgumentOutOfRangeException(nameof(densityBucket));

        return Hash(writer =>
        {
            writer.Write("LunarRay.FoliageKey.v1");
            writer.Write(origin.X);
            writer.Write(origin.Y);
            writer.Write(origin.Z);
            writer.Write(densityBucket);
            writer.Write(seed);
            writer.Write(foliageContentFingerprint);
            writer.Write(algorithmVersion);
            writer.Write(regions.Count);
            foreach (var region in regions)
            {
                writer.Write(region.CoverId ?? string.Empty);
                writer.Write(region.Density);
                writer.Write(region.WorldContours.Count);
                foreach (var contour in region.WorldContours)
                {
                    writer.Write(contour.Count);
                    foreach (var point in contour)
                    {
                        writer.Write(point.X);
                        writer.Write(point.Y);
                        writer.Write(point.Z);
                    }
                }
            }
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
}
