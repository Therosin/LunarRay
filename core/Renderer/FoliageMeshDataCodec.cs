using System.Numerics;
using LunarRay.Core.Mesher;

namespace LunarRay.Core.Renderer;

/// <summary>Versioned CPU-only encoding of foliage mesh data.</summary>
internal static class FoliageMeshDataCodec
{
    private const uint Magic = 0x464F4C47; // FOLG
    private const int Version = 2;
    private const int MaxEntries = 1024;
    private const int MaxVertices = 1_000_000;
    private const int MaxBytes = 64 * 1024 * 1024;
    private const int MaxStringBytes = 16384;
    private static readonly System.Text.UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Serialize(IReadOnlyDictionary<string, FoliageMeshData> data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Count > MaxEntries) throw new InvalidDataException("Too many foliage entries.");
        using var stream = new BoundedStream();
        using var writer = new BinaryWriter(stream, Utf8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write(data.Count);
        foreach (var (texture, mesh) in data)
        {
            if (mesh is null || mesh.Vertices.Count > MaxVertices || mesh.Normals.Count != mesh.Vertices.Count
                || mesh.UVs.Count != mesh.Vertices.Count || mesh.Indices.Count > MaxVertices * 6
                || mesh.Indices.Count % 3 != 0)
                throw new InvalidDataException("Invalid foliage mesh counts.");
            WriteString(writer, texture);
            WriteList(writer, mesh.Vertices);
            WriteList(writer, mesh.Normals);
            writer.Write(mesh.UVs.Count);
            foreach (var uv in mesh.UVs) { WriteFloat(writer, uv.X); WriteFloat(writer, uv.Y); }
            writer.Write(mesh.Indices.Count);
            foreach (int index in mesh.Indices)
            {
                if ((uint)index >= (uint)mesh.Vertices.Count) throw new InvalidDataException("Invalid foliage index.");
                writer.Write(index);
            }
        }
        writer.Flush();
        byte[] payload = stream.ToArray();
        byte[] result = new byte[payload.Length + 32];
        payload.CopyTo(result, 0);
        System.Security.Cryptography.SHA256.HashData(payload, result.AsSpan(payload.Length));
        return result;
    }

    internal static IReadOnlyDictionary<string, FoliageMeshData> Deserialize(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12 + 32 || data.Length > MaxBytes) throw new InvalidDataException("Invalid foliage data size.");
        var payload = data[..^32];
        Span<byte> hash = stackalloc byte[32];
        System.Security.Cryptography.SHA256.HashData(payload, hash);
        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(hash, data[^32..]))
            throw new InvalidDataException("Foliage data checksum mismatch.");
        using var stream = new MemoryStream(payload.ToArray(), writable: false);
        using var reader = new BinaryReader(stream, Utf8);
        if (reader.ReadUInt32() != Magic || reader.ReadInt32() != Version)
            throw new InvalidDataException("Unsupported foliage data header.");
        int count = reader.ReadInt32();
        if (count < 0 || count > MaxEntries) throw new InvalidDataException("Invalid foliage entry count.");
        var result = new Dictionary<string, FoliageMeshData>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < count; i++)
        {
            string texture = ReadString(reader);
            var mesh = new FoliageMeshData();
            int vc = reader.ReadInt32();
            if (vc < 0 || vc > MaxVertices || (long)vc * 12 > stream.Length - stream.Position) throw new InvalidDataException("Invalid vertex count.");
            for (int j = 0; j < vc; j++) mesh.Vertices.Add(ReadVector3(reader));
            int nc = reader.ReadInt32();
            if (nc != vc) throw new InvalidDataException("Normal count mismatch.");
            for (int j = 0; j < nc; j++) mesh.Normals.Add(ReadVector3(reader));
            int uc = reader.ReadInt32();
            if (uc != vc) throw new InvalidDataException("UV count mismatch.");
            for (int j = 0; j < uc; j++) mesh.UVs.Add(new Vector2(ReadFloat(reader), ReadFloat(reader)));
            int ic = reader.ReadInt32();
            if (ic < 0 || ic > MaxVertices * 6 || ic % 3 != 0 || (long)ic * 4 > stream.Length - stream.Position) throw new InvalidDataException("Invalid index count.");
            for (int j = 0; j < ic; j++)
            {
                int idx = reader.ReadInt32();
                if (idx < 0 || idx >= vc) throw new InvalidDataException("Index outside vertex array.");
                mesh.Indices.Add(idx);
            }
            if (!result.TryAdd(texture, mesh)) throw new InvalidDataException("Duplicate texture.");
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing foliage data.");
        return result;
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        if (string.IsNullOrEmpty(value)) throw new InvalidDataException("Empty texture.");
        byte[] bytes = Utf8.GetBytes(value);
        if (bytes.Length > MaxStringBytes) throw new InvalidDataException("Texture name too long.");
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadString(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length <= 0 || length > MaxStringBytes || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("Invalid texture name.");
        return Utf8.GetString(reader.ReadBytes(length));
    }

    private static void WriteList(BinaryWriter writer, List<Vector3> list)
    {
        writer.Write(list.Count);
        foreach (var v in list) { WriteFloat(writer, v.X); WriteFloat(writer, v.Y); WriteFloat(writer, v.Z); }
    }

    private static Vector3 ReadVector3(BinaryReader reader) =>
        new(ReadFloat(reader), ReadFloat(reader), ReadFloat(reader));

    private static float ReadFloat(BinaryReader reader)
    {
        float value = reader.ReadSingle();
        if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite foliage geometry.");
        return value;
    }

    private static void WriteFloat(BinaryWriter writer, float value)
    {
        if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite foliage geometry.");
        writer.Write(value);
    }

    private sealed class BoundedStream : MemoryStream
    {
        private void Check(int count)
        {
            if (Position + count > MaxBytes - 32) throw new InvalidDataException("Foliage data too large.");
        }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    }
}
