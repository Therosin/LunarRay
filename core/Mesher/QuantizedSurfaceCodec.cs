using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using LunarRay.Core.Persistence;
using LunarRay.Core.World;

namespace LunarRay.Core.Mesher;

/// <summary>
/// Compact codec for persisted quantized <see cref="SurfaceOctree"/> snapshots.
/// Wraps <see cref="OctreeBinaryCodec"/> and carries the region needed to re-adopt the tree.
/// </summary>
public static class QuantizedSurfaceCodec
{
    private static readonly byte[] Magic = [(byte)'L', (byte)'Q', (byte)'S', (byte)'C'];
    public const ushort FormatVersion = 1;
    private const int MaxPayloadBytes = 8 * 1024 * 1024;
    private const int MaxNodes = 100_000;

    public static byte[] Serialize(SurfaceOctree snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        world.Root.OverwriteFrom(snapshot.ExportEditableRoot());
        world.SetWorldBounds(snapshot.Region.Origin, snapshot.Region.Size);

        byte[] payload = OctreeBinaryCodec.Serialize(world);
        if (payload.Length > MaxPayloadBytes)
            throw new InvalidDataException("Quantized surface exceeds the payload limit.");

        // `Deserialize` rejects structurally invalid payloads (expansion size, node count, depth,
        // node tags and trailing data). Enforce the identical limits before returning bytes so an
        // over-limit product is treated as a cache miss instead of being persisted and rejected on
        // every read, which would rebuild and re-persist it forever.
        ValidatePayload(payload);

        using var output = new MemoryStream();
        output.Write(Magic, 0, Magic.Length);
        using (var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(FormatVersion);
            writer.Write(snapshot.Region.Origin.X);
            writer.Write(snapshot.Region.Origin.Y);
            writer.Write(snapshot.Region.Origin.Z);
            writer.Write(snapshot.Region.Size);
            writer.Write(payload.Length);
        }
        output.Write(payload, 0, payload.Length);
        return output.ToArray();
    }

    public static SurfaceOctree Deserialize(ReadOnlySpan<byte> bytes, ISurfaceContent content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (bytes.Length < Magic.Length + sizeof(ushort) + (4 * sizeof(float)) + sizeof(int))
            throw new InvalidDataException("Quantized surface data is too short.");

        for (int i = 0; i < Magic.Length; i++)
        {
            if (bytes[i] != Magic[i])
                throw new InvalidDataException("Invalid quantized surface magic header.");
        }

        int offset = Magic.Length;
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(offset, sizeof(ushort)));
        offset += sizeof(ushort);
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported quantized surface format version {version} (expected {FormatVersion}).");

        float ox = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset, sizeof(float))); offset += sizeof(float);
        float oy = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset, sizeof(float))); offset += sizeof(float);
        float oz = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset, sizeof(float))); offset += sizeof(float);
        float size = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(offset, sizeof(float))); offset += sizeof(float);
        int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(offset, sizeof(int))); offset += sizeof(int);

        if (payloadLength < 6 || payloadLength > MaxPayloadBytes || payloadLength != bytes.Length - offset)
            throw new InvalidDataException("Quantized surface payload length is invalid.");

        var region = new MeshRegion(new System.Numerics.Vector3(ox, oy, oz), size);
        ValidatePayload(bytes.Slice(offset, payloadLength));
        var world = OctreeBinaryCodec.Deserialize(bytes.Slice(offset, payloadLength));
        return SurfaceOctree.Adopt(world.Root, region, content);
    }

    private static void ValidatePayload(ReadOnlySpan<byte> payload)
    {
        if (!payload[..4].SequenceEqual("LRCH"u8) ||
            BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(4, 2)) != OctreeBinaryCodec.FormatVersion)
            throw new InvalidDataException("Unsupported octree payload.");
        using var input = new MemoryStream(payload[6..].ToArray(), false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var bounded = new MemoryStream();
        byte[] buffer = new byte[8192];
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) != 0)
        {
            if (bounded.Length + read > MaxPayloadBytes)
                throw new InvalidDataException("Octree expansion exceeds limit.");
            bounded.Write(buffer, 0, read);
        }
        bounded.Position = 0;
        using var reader = new BinaryReader(bounded);
        int palette = reader.ReadUInt16();
        for (int i = 0; i < palette; i++)
        {
            int length = reader.Read7BitEncodedInt();
            if (length < 0 || length > 65536 || length > bounded.Length - bounded.Position)
                throw new InvalidDataException("Invalid palette string.");
            bounded.Position += length;
        }
        int nodes = 0;
        void Node(int depth)
        {
            if (depth > 16 || ++nodes > MaxNodes) throw new InvalidDataException("Octree exceeds limits.");
            byte tag = reader.ReadByte();
            if (tag == 0) return;
            if (tag == 2) { for (int i = 0; i < 8; i++) Node(depth + 1); return; }
            if (tag != 1) throw new InvalidDataException("Invalid node tag.");
            int flags = reader.ReadByte();
            int count = 0;
            for (int bit = 1; bit <= 4; bit++) if ((flags & (1 << bit)) != 0) count += 2;
            if ((flags & 32) != 0) count += 3;
            if ((flags & 64) != 0) count += 120;
            if ((flags & 128) != 0) count += 12;
            if (count > bounded.Length - bounded.Position) throw new InvalidDataException("Truncated node.");
            bounded.Position += count;
        }
        Node(0);
        if (bounded.Position != bounded.Length) throw new InvalidDataException("Trailing octree data.");
    }

    /// <summary>Conservative accounting for decoded nodes, payloads, arrays and path strings.</summary>
    public static long EstimateResidentBytes(SurfaceOctree snapshot)
    {
        long bytes = 32768;
        void Visit(SurfaceOctree.Node node, int depth)
        {
            bytes += 1024 + (depth * 16L);
            if (node.Children is { } children)
                foreach (var child in children) Visit(child, depth + 1);
            if (node.Leaf is { } leaf)
            {
                var data = leaf.Data;
                bytes += 2L * ((data.BlockId?.Length ?? 0) + (data.ResourceId?.Length ?? 0)
                    + (data.CoverId?.Length ?? 0) + (data.EffectId?.Length ?? 0)
                    + (data.SubmergedFluidId?.Length ?? 0));
                for (int i = 0; i < 6; i++) bytes += 2L * (data.GetStoredFaceMaterial((OctreeFace)i)?.Length ?? 0);
            }
        }
        Visit(snapshot.Root, 0);
        return bytes;
    }
}
