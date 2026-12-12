using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using LunarRay.Core.Mesher;
using LunarRay.Core.World;

namespace LunarRay.Core.Renderer;

internal sealed record SurfaceBatchProduct(SurfaceDrawBatch[] Batches, FoliageRegion[] Foliage, SurfaceBuildStats Stats);

/// <summary>Versioned, bounded encoding of pre-atlas CPU batches. No graphics context is needed.</summary>
internal static class SurfaceDrawBatchCodec
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private const int MaxBatches = 4096;
    private const int MaxIndices = 3 * 1024 * 1024;
    private const int MaxStringBytes = 16 * 1024;
    private const int HashSize = 32;
    private const uint Magic = 0x42445253; // SRDB, little endian
    private const int Version = 1;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Serialize(IReadOnlyList<SurfaceDrawBatch> batches) =>
        SerializeProduct(new SurfaceBatchProduct(batches.ToArray(), [], default));

    internal static byte[] SerializeProduct(SurfaceBatchProduct product)
    {
        ArgumentNullException.ThrowIfNull(product);
        var batches = product.Batches;
        using var stream = new BoundedStream();
        using var writer = new BinaryWriter(stream, Utf8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        WriteCount(writer, batches.Length, MaxBatches);
        foreach (var batch in batches)
        {
            if (batch is null || batch.AtlasPage != -1 || batch.AtlasMetadata is not null || batch.VertexColors is not null)
                throw new InvalidDataException("Only pre-atlas batches can be encoded.");
            WriteMaterial(writer, batch.Material);
            WriteString(writer, batch.MaterialKey);
            int vertexCount = batch.Vertices.Length;
            WriteCount(writer, vertexCount, SurfaceDrawBatches.MaxVertices);
            foreach (var vertex in batch.Vertices)
            {
                WriteVector3(writer, vertex.Position);
                WriteVector3(writer, vertex.Normal);
                WriteFloat(writer, vertex.UV.X);
                WriteFloat(writer, vertex.UV.Y);
            }
            WriteCount(writer, batch.Indices.Length, MaxIndices);
            if (batch.Indices.Length % 3 != 0)
                throw new InvalidDataException("Indices must contain whole triangles.");
            foreach (ushort index in batch.Indices)
            {
                if (index >= vertexCount) throw new InvalidDataException("Index outside vertex array.");
                writer.Write(index);
            }
            writer.Write(batch.BlendMaterials is not null);
            if (batch.BlendMaterials is { } materials)
            {
                if (materials.Length != vertexCount) throw new InvalidDataException("Invalid blend material count.");
                foreach (var material in materials)
                {
                    writer.Write(material.HasValue);
                    if (material.HasValue) WriteMaterial(writer, material.Value);
                }
            }
            writer.Write(batch.BlendWeights is not null);
            if (batch.BlendWeights is { } weights)
            {
                if (weights.Length != vertexCount) throw new InvalidDataException("Invalid blend weight count.");
                foreach (float weight in weights) WriteFloat(writer, weight);
            }
        }
        writer.Write(product.Stats.VisitedBranches);
        writer.Write(product.Stats.ClipOperations);
        writer.Write(product.Stats.Triangles);
        writer.Write(product.Stats.AllocatedBytes);
        WriteCount(writer, product.Foliage.Length, MaxBatches);
        foreach (var region in product.Foliage)
        {
            WriteString(writer, region.CoverId);
            WriteDensity(writer, region.Density);
            WriteCount(writer, region.WorldContours.Count, MaxBatches);
            foreach (var contour in region.WorldContours)
            {
                WriteCount(writer, contour.Count, SurfaceDrawBatches.MaxVertices);
                foreach (var point in contour) WriteVector3(writer, point);
            }
        }
        writer.Flush();
        byte[] payload = stream.ToArray();
        byte[] result = new byte[payload.Length + HashSize];
        payload.CopyTo(result, 0);
        SHA256.HashData(payload, result.AsSpan(payload.Length));
        return result;
    }

    internal static SurfaceDrawBatch[] Deserialize(ReadOnlySpan<byte> data) => DeserializeProduct(data).Batches;

    internal static SurfaceBatchProduct DeserializeProduct(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 + HashSize || data.Length > MaxBytes)
            throw new InvalidDataException("Invalid batch data size.");
        var payload = data[..^HashSize];
        Span<byte> hash = stackalloc byte[HashSize];
        SHA256.HashData(payload, hash);
        if (!CryptographicOperations.FixedTimeEquals(hash, data[^HashSize..]))
            throw new InvalidDataException("Batch data checksum mismatch.");
        try
        {
            using var stream = new MemoryStream(payload.ToArray(), writable: false);
            using var reader = new BinaryReader(stream, Utf8);
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != Version)
                throw new InvalidDataException("Unsupported batch data header.");
            int count = ReadCount(reader, MaxBatches, 1);
            var result = new SurfaceDrawBatch[count];
            for (int b = 0; b < count; b++)
            {
                var material = ReadMaterial(reader);
                string? key = ReadString(reader);
                int verticesCount = ReadCount(reader, SurfaceDrawBatches.MaxVertices, 32);
                var vertices = new SurfaceVertex[verticesCount];
                for (int i = 0; i < vertices.Length; i++)
                    vertices[i] = new SurfaceVertex(ReadVector3(reader), ReadVector3(reader),
                        new Vector2(ReadFloat(reader), ReadFloat(reader)));
                int indexCount = ReadCount(reader, MaxIndices, 2);
                if (indexCount % 3 != 0) throw new InvalidDataException("Indices must contain whole triangles.");
                var indices = new ushort[indexCount];
                for (int i = 0; i < indices.Length; i++)
                {
                    indices[i] = reader.ReadUInt16();
                    if (indices[i] >= verticesCount) throw new InvalidDataException("Index outside vertex array.");
                }
                SurfaceMaterial?[]? materials = null;
                if (ReadBool(reader))
                {
                    RequireRemaining(reader, verticesCount);
                    materials = new SurfaceMaterial?[verticesCount];
                    for (int i = 0; i < materials.Length; i++)
                        if (ReadBool(reader)) materials[i] = ReadMaterial(reader);
                }
                float[]? weights = null;
                if (ReadBool(reader))
                {
                    RequireRemaining(reader, (long)verticesCount * 4);
                    weights = new float[verticesCount];
                    for (int i = 0; i < weights.Length; i++) weights[i] = ReadFloat(reader);
                }
                result[b] = new SurfaceDrawBatch(material, vertices, indices, MaterialKey: key,
                    BlendMaterials: materials, BlendWeights: weights);
            }
            var stats = new SurfaceBuildStats(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt64());
            int foliageCount = ReadCount(reader, MaxBatches, 12);
            var foliage = new FoliageRegion[foliageCount];
            for (int i = 0; i < foliage.Length; i++)
            {
                string? cover = ReadString(reader);
                float density = ReadDensity(reader);
                int contourCount = ReadCount(reader, MaxBatches, 4);
                var contours = new IReadOnlyList<Vector3>[contourCount];
                for (int j = 0; j < contours.Length; j++)
                {
                    int pointsCount = ReadCount(reader, SurfaceDrawBatches.MaxVertices, 12);
                    var points = new Vector3[pointsCount];
                    for (int k = 0; k < points.Length; k++) points[k] = ReadVector3(reader);
                    contours[j] = points;
                }
                foliage[i] = new FoliageRegion(cover!, density, contours);
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Trailing batch data.");
            return new SurfaceBatchProduct(result, foliage, stats);
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated batch data.", ex); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 in batch data.", ex); }
    }

    private static void WriteMaterial(BinaryWriter writer, SurfaceMaterial material)
    {
        if (string.IsNullOrWhiteSpace(material.BaseId))
            throw new InvalidDataException("Material requires a primary base identifier.");
        if ((uint)material.Face > 5 || (uint)material.Opacity > 2 || (uint)material.Feather > 2)
            throw new InvalidDataException("Invalid material descriptor.");
        WriteString(writer, material.BaseId);
        WriteString(writer, material.ResourceId);
        WriteString(writer, material.CoverId);
        WriteString(writer, material.EffectId);
        writer.Write((byte)material.Face);
        writer.Write((byte)material.Opacity);
        writer.Write((byte)material.Feather);
        writer.Write(material.BiomeBlend);
    }

    private static SurfaceMaterial ReadMaterial(BinaryReader reader)
    {
        string? baseId = ReadString(reader);
        string? resource = ReadString(reader);
        string? cover = ReadString(reader);
        string? effect = ReadString(reader);
        byte face = reader.ReadByte(), opacity = reader.ReadByte(), feather = reader.ReadByte();
        bool biome = ReadBool(reader);
        if (string.IsNullOrWhiteSpace(baseId))
            throw new InvalidDataException("Material requires a primary base identifier.");
        if (face > 5 || opacity > 2 || feather > 2) throw new InvalidDataException("Invalid material descriptor.");
        return new SurfaceMaterial(baseId, resource, cover, effect, (OctreeFace)face,
            (SurfaceOpacity)opacity, (SurfaceFeather)feather, biome);
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        if (value is null) { writer.Write(-1); return; }
        int length;
        try { length = Utf8.GetByteCount(value); }
        catch (EncoderFallbackException ex) { throw new InvalidDataException("Invalid material string.", ex); }
        WriteCount(writer, length, MaxStringBytes);
        writer.Write(Utf8.GetBytes(value));
    }

    private static string? ReadString(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length == -1) return null;
        if (length < 0 || length > MaxStringBytes) throw new InvalidDataException("Invalid string length.");
        RequireRemaining(reader, length);
        return Utf8.GetString(reader.ReadBytes(length));
    }

    private static void WriteCount(BinaryWriter writer, int count, int max)
    {
        if (count < 0 || count > max) throw new InvalidDataException("Batch data count exceeds limit.");
        writer.Write(count);
    }

    private static int ReadCount(BinaryReader reader, int max, int bytesPerItem)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > max) throw new InvalidDataException("Batch data count exceeds limit.");
        RequireRemaining(reader, (long)count * bytesPerItem);
        return count;
    }

    private static void RequireRemaining(BinaryReader reader, long count)
    {
        if (count > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Truncated batch data.");
    }

    private static bool ReadBool(BinaryReader reader) => reader.ReadByte() switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("Invalid boolean in batch data."),
    };

    private static void WriteFloat(BinaryWriter writer, float value)
    {
        if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite surface batch geometry.");
        writer.Write(value);
    }

    private static float ReadFloat(BinaryReader reader)
    {
        float value = reader.ReadSingle();
        if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite surface batch geometry.");
        return value;
    }

    private static void WriteVector3(BinaryWriter writer, Vector3 v)
    {
        WriteFloat(writer, v.X); WriteFloat(writer, v.Y); WriteFloat(writer, v.Z);
    }

    private static Vector3 ReadVector3(BinaryReader reader) =>
        new(ReadFloat(reader), ReadFloat(reader), ReadFloat(reader));

    private static void WriteDensity(BinaryWriter writer, float density)
    {
        if (!float.IsFinite(density) || density < 0f) throw new InvalidDataException("Invalid foliage density.");
        writer.Write(density);
    }

    private static float ReadDensity(BinaryReader reader)
    {
        float density = reader.ReadSingle();
        if (!float.IsFinite(density) || density < 0f) throw new InvalidDataException("Invalid foliage density.");
        return density;
    }

    private sealed class BoundedStream : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }
        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }
        private void Check(int count)
        {
            if (Position + count > MaxBytes - HashSize) throw new InvalidDataException("Batch data exceeds size limit.");
        }
    }
}
