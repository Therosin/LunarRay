/**
 * Copyright (C) 2026 Theros <https://github.com/therosin>
 *
 * This file is part of LunarRay.
 *
 * LunarRay is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * LunarRay is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with LunarRay.  If not, see <https://www.gnu.org/licenses/>.
 */

using System.IO.Compression;
using System.Numerics;
using System.Text;
using LunarRay.Core.World;

namespace LunarRay.Core.Persistence;

/// <summary>
/// Compact, versioned binary codec (.lrch) for <see cref="EditableOctreeWorld"/> trees.
/// Used identically for modified terrain chunks and voxel-backed entity grids.
/// Stores a per-file string material palette so adding/reordering content assets never shifts saved IDs.
/// </summary>
public static class OctreeBinaryCodec
{
    public const ushort FormatVersion = 1;
    private static readonly byte[] Magic = [(byte)'L', (byte)'R', (byte)'C', (byte)'H'];

    private const byte NodeTagEmptyLeaf = 0;
    private const byte NodeTagPayloadLeaf = 1;
    private const byte NodeTagInternal = 2;

    [Flags]
    private enum LeafFlags : byte
    {
        None = 0,
        Solid = 1 << 0,
        Block = 1 << 1,
        Resource = 1 << 2,
        Cover = 1 << 3,
        Effect = 1 << 4,
        Fluid = 1 << 5,
        Geometry = 1 << 6,
        FaceMaterials = 1 << 7,
    }

    public static byte[] Serialize(EditableOctreeWorld world)
    {
        ArgumentNullException.ThrowIfNull(world);

        using var output = new MemoryStream();
        output.Write(Magic, 0, Magic.Length);
        using (var headerWriter = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true))
        {
            headerWriter.Write(FormatVersion);
        }

        var palette = new List<string>();
        var paletteLookup = new Dictionary<string, ushort>(StringComparer.Ordinal);
        CollectPalette(world.Root, palette, paletteLookup);

        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new BinaryWriter(gzip, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write((ushort)palette.Count);
            for (int i = 0; i < palette.Count; i++)
                writer.Write(palette[i]);

            WriteNode(writer, world.Root, paletteLookup);
        }

        return output.ToArray();
    }

    public static EditableOctreeWorld Deserialize(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Magic.Length + sizeof(ushort))
            throw new InvalidDataException("Octree binary data is too short.");

        for (int i = 0; i < Magic.Length; i++)
        {
            if (bytes[i] != Magic[i])
                throw new InvalidDataException("Invalid .lrch octree magic header.");
        }

        ushort version = BitConverter.ToUInt16(bytes.Slice(Magic.Length, sizeof(ushort)));
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported .lrch octree format version {version} (expected {FormatVersion}).");

        using var input = new MemoryStream(bytes.Slice(Magic.Length + sizeof(ushort)).ToArray(), writable: false);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip, Encoding.UTF8);

        int paletteCount = reader.ReadUInt16();
        var palette = new string[paletteCount];
        for (int i = 0; i < paletteCount; i++)
            palette[i] = reader.ReadString();

        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        ReadNode(reader, world.Root, palette, depth: 0);
        return world;
    }

    public static void SaveToFileAtomic(string filePath, EditableOctreeWorld world)
    {
        byte[] data = Serialize(world);
        WriteBytesAtomic(filePath, data);
    }

    public static EditableOctreeWorld LoadFromFile(string filePath)
    {
        byte[] data = File.ReadAllBytes(filePath);
        return Deserialize(data);
    }

    internal static void WriteBytesAtomic(string filePath, byte[] data)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        string tempPath = filePath + ".tmp";
        File.WriteAllBytes(tempPath, data);
        File.Move(tempPath, filePath, overwrite: true);
    }

    internal static void WriteTextAtomic(string filePath, string content)
    {
        WriteBytesAtomic(filePath, Encoding.UTF8.GetBytes(content));
    }

    private static void CollectPalette(EditableOctreeNode node, List<string> palette, Dictionary<string, ushort> lookup)
    {
        if (node.IsInternal)
        {
            for (byte i = 0; i < 8; i++)
                CollectPalette(node.GetChildOrThrow(i), palette, lookup);
            return;
        }

        RegisterString(node.BlockId, palette, lookup);
        RegisterString(node.ResourceId, palette, lookup);
        RegisterString(node.CoverId, palette, lookup);
        RegisterString(node.EffectId, palette, lookup);
        RegisterString(node.SubmergedFluidId, palette, lookup);
        for (int f = 0; f < 6; f++)
            RegisterString(node.GetStoredFaceMaterial((OctreeFace)f), palette, lookup);
    }

    private static void RegisterString(string? value, List<string> palette, Dictionary<string, ushort> lookup)
    {
        if (string.IsNullOrEmpty(value) || lookup.ContainsKey(value))
            return;
        if (palette.Count >= ushort.MaxValue - 1)
            throw new InvalidOperationException("Octree string palette exceeds maximum entries (65534).");

        palette.Add(value);
        lookup[value] = (ushort)palette.Count; // 1-based; 0 = null
    }

    private static ushort GetPaletteId(string? value, Dictionary<string, ushort> lookup)
        => string.IsNullOrEmpty(value) ? (ushort)0 : lookup[value];

    private static string? ResolvePaletteId(ushort id, string[] palette)
    {
        if (id == 0)
            return null;
        int idx = id - 1;
        if ((uint)idx >= (uint)palette.Length)
            throw new InvalidDataException($"Corrupt .lrch palette reference {id} (palette size {palette.Length}).");
        return palette[idx];
    }

    private static void WriteNode(BinaryWriter writer, EditableOctreeNode node, Dictionary<string, ushort> lookup)
    {
        if (node.IsInternal)
        {
            writer.Write(NodeTagInternal);
            for (byte i = 0; i < 8; i++)
                WriteNode(writer, node.GetChildOrThrow(i), lookup);
            return;
        }

        bool hasFaceMaterials = false;
        for (int f = 0; f < 6; f++)
        {
            if (!string.IsNullOrEmpty(node.GetStoredFaceMaterial((OctreeFace)f)))
            {
                hasFaceMaterials = true;
                break;
            }
        }

        bool hasGeometry = node.HasAnyGeometryDeformation;
        bool hasFluid = node.FluidLevel != 0 || !string.IsNullOrEmpty(node.SubmergedFluidId);

        if (node.Kind == OctreeNodeKind.Empty && !node.HasLayeredState && !hasGeometry && !hasFaceMaterials)
        {
            writer.Write(NodeTagEmptyLeaf);
            return;
        }

        writer.Write(NodeTagPayloadLeaf);
        var flags = LeafFlags.None;
        if (node.Kind == OctreeNodeKind.Solid) flags |= LeafFlags.Solid;
        if (!string.IsNullOrEmpty(node.BlockId)) flags |= LeafFlags.Block;
        if (!string.IsNullOrEmpty(node.ResourceId)) flags |= LeafFlags.Resource;
        if (!string.IsNullOrEmpty(node.CoverId)) flags |= LeafFlags.Cover;
        if (!string.IsNullOrEmpty(node.EffectId)) flags |= LeafFlags.Effect;
        if (hasFluid) flags |= LeafFlags.Fluid;
        if (hasGeometry) flags |= LeafFlags.Geometry;
        if (hasFaceMaterials) flags |= LeafFlags.FaceMaterials;

        writer.Write((byte)flags);

        if (flags.HasFlag(LeafFlags.Block)) writer.Write(GetPaletteId(node.BlockId, lookup));
        if (flags.HasFlag(LeafFlags.Resource)) writer.Write(GetPaletteId(node.ResourceId, lookup));
        if (flags.HasFlag(LeafFlags.Cover)) writer.Write(GetPaletteId(node.CoverId, lookup));
        if (flags.HasFlag(LeafFlags.Effect)) writer.Write(GetPaletteId(node.EffectId, lookup));
        if (flags.HasFlag(LeafFlags.Fluid))
        {
            writer.Write(node.FluidLevel);
            writer.Write(GetPaletteId(node.SubmergedFluidId, lookup));
        }

        if (flags.HasFlag(LeafFlags.Geometry))
        {
            for (int f = 0; f < 6; f++)
                writer.Write(node.GetFaceOffset((OctreeFace)f));
            for (int c = 0; c < 8; c++)
            {
                var d = node.GetCornerDisplacement((OctreeCorner)c);
                writer.Write(d.X);
                writer.Write(d.Y);
                writer.Write(d.Z);
            }
        }

        if (flags.HasFlag(LeafFlags.FaceMaterials))
        {
            for (int f = 0; f < 6; f++)
                writer.Write(GetPaletteId(node.GetStoredFaceMaterial((OctreeFace)f), lookup));
        }
    }

    private static void ReadNode(BinaryReader reader, EditableOctreeNode target, string[] palette, int depth)
    {
        if (depth > 16)
            throw new InvalidDataException("Octree binary depth exceeds maximum limit (16).");

        byte tag = reader.ReadByte();
        switch (tag)
        {
            case NodeTagEmptyLeaf:
                target.ForceLeafState(OctreeCellState.Empty);
                return;

            case NodeTagInternal:
                target.ForceLeafState(OctreeCellState.Empty);
                target.Subdivide();
                for (byte i = 0; i < 8; i++)
                    ReadNode(reader, target.GetChildOrThrow(i), palette, depth + 1);
                return;

            case NodeTagPayloadLeaf:
                var flags = (LeafFlags)reader.ReadByte();
                target.ForceLeafState(flags.HasFlag(LeafFlags.Solid) ? OctreeCellState.Solid : OctreeCellState.Empty);

                if (flags.HasFlag(LeafFlags.Block))
                    target.SetBlockId(ResolvePaletteId(reader.ReadUInt16(), palette));
                if (flags.HasFlag(LeafFlags.Resource))
                    target.SetResourceId(ResolvePaletteId(reader.ReadUInt16(), palette));
                if (flags.HasFlag(LeafFlags.Cover))
                    target.SetCoverId(ResolvePaletteId(reader.ReadUInt16(), palette));
                if (flags.HasFlag(LeafFlags.Effect))
                    target.SetEffectId(ResolvePaletteId(reader.ReadUInt16(), palette));
                if (flags.HasFlag(LeafFlags.Fluid))
                {
                    target.SetFluidLevel(reader.ReadByte());
                    target.SetSubmergedFluidId(ResolvePaletteId(reader.ReadUInt16(), palette));
                }

                if (flags.HasFlag(LeafFlags.Geometry))
                {
                    for (int f = 0; f < 6; f++)
                        target.AddFaceOffset((OctreeFace)f, reader.ReadSingle());
                    for (int c = 0; c < 8; c++)
                    {
                        float dx = reader.ReadSingle();
                        float dy = reader.ReadSingle();
                        float dz = reader.ReadSingle();
                        target.AddCornerDisplacement((OctreeCorner)c, new Vector3(dx, dy, dz));
                    }
                }

                if (flags.HasFlag(LeafFlags.FaceMaterials))
                {
                    for (int f = 0; f < 6; f++)
                        target.SetStoredFaceMaterial((OctreeFace)f, ResolvePaletteId(reader.ReadUInt16(), palette));
                }
                return;

            default:
                throw new InvalidDataException($"Unknown .lrch octree node tag {tag}.");
        }
    }
}
