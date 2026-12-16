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

using System.Numerics;
using System.Runtime.CompilerServices;
using LunarRay.Core.World.Streaming;

namespace LunarRay.Core.World;

public readonly record struct VoxelLightSample(float Sky01, float Block01, float Ao);

/// <summary>
/// Compact per-chunk 16x16x16 dual-channel light volume.
/// High nibble stores SkyLight [0..15]; low nibble stores BlockLight [0..15].
/// </summary>
public sealed class ChunkLightVolume
{
    public const int Resolution = 16;
    public const int CellCount = Resolution * Resolution * Resolution;

    private readonly byte[] _data = new byte[CellCount];

    public long Revision { get; internal set; }
    public bool IsLit { get; internal set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Index(int x, int y, int z) => (y << 8) | (z << 4) | x;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte GetRaw(int index) => _data[index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSky(int index) => (_data[index] >> 4) & 0x0F;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSky(int x, int y, int z) => (_data[Index(x, y, z)] >> 4) & 0x0F;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetBlock(int index) => _data[index] & 0x0F;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetBlock(int x, int y, int z) => _data[Index(x, y, z)] & 0x0F;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSky(int index, int value)
    {
        int clamped = Math.Clamp(value, 0, 15);
        _data[index] = (byte)((_data[index] & 0x0F) | (clamped << 4));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetSky(int x, int y, int z, int value) => SetSky(Index(x, y, z), value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBlock(int index, int value)
    {
        int clamped = Math.Clamp(value, 0, 15);
        _data[index] = (byte)((_data[index] & 0xF0) | clamped);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBlock(int x, int y, int z, int value) => SetBlock(Index(x, y, z), value);

    public void Clear() => Array.Clear(_data);

    public void ClearBlockChannel()
    {
        for (int i = 0; i < _data.Length; i++)
            _data[i] &= 0xF0;
    }

    public void ClearSkyChannel()
    {
        for (int i = 0; i < _data.Length; i++)
            _data[i] &= 0x0F;
    }

    internal void CopyTo(Span<byte> destination) => _data.AsSpan().CopyTo(destination);

    internal bool SequenceEquals(ReadOnlySpan<byte> other) => _data.AsSpan().SequenceEqual(other);

    /// <summary>
    /// Smoothly samples dual-channel voxel light and baked corner AO for a surface vertex.
    /// Samples just outside the surface along <paramref name="normal"/> across a 2x2 tangent
    /// neighborhood (skipping opaque cells so solid neighbors don't darken open faces).
    /// </summary>
    public static VoxelLightSample SampleSmooth(
        Vector3 worldPos,
        Vector3 normal,
        Func<OctreeChunkCoord, ChunkLightVolume?> lookup,
        Func<int, int, int, bool>? isOpaqueCell,
        float chunkWorldSize)
    {
        float cellSize = chunkWorldSize / Resolution;
        if (cellSize <= 0f)
            return new VoxelLightSample(1f, 0f, 1f);

        Vector3 n = normal.LengthSquared() > 1e-6f ? Vector3.Normalize(normal) : Vector3.UnitY;
        Vector3 samplePos = worldPos + n * (0.45f * cellSize);

        float gx = samplePos.X / cellSize;
        float gy = samplePos.Y / cellSize;
        float gz = samplePos.Z / cellSize;

        float ax = MathF.Abs(n.X);
        float ay = MathF.Abs(n.Y);
        float az = MathF.Abs(n.Z);

        // Determine tangent axes for 2x2 smooth filtering in the surface plane
        int axis0, axis1, fixedAxis;
        if (ay >= ax && ay >= az)
        {
            fixedAxis = 1; axis0 = 0; axis1 = 2;
        }
        else if (ax >= az)
        {
            fixedAxis = 0; axis0 = 1; axis1 = 2;
        }
        else
        {
            fixedAxis = 2; axis0 = 0; axis1 = 1;
        }

        Span<float> g = [gx, gy, gz];
        int fixedCell = (int)MathF.Floor(g[fixedAxis]);

        float c0 = g[axis0] - 0.5f;
        float c1 = g[axis1] - 0.5f;
        int b0 = (int)MathF.Floor(c0);
        int b1 = (int)MathF.Floor(c1);
        float f0 = Math.Clamp(c0 - b0, 0f, 1f);
        float f1 = Math.Clamp(c1 - b1, 0f, 1f);

        float skySum = 0f;
        float blockSum = 0f;
        float weightSum = 0f;
        int opaqueAdjacent = 0;

        Span<int> cell = stackalloc int[3];
        cell[fixedAxis] = fixedCell;

        for (int du = 0; du <= 1; du++)
        {
            float wu = du == 0 ? (1f - f0) : f0;
            cell[axis0] = b0 + du;
            for (int dv = 0; dv <= 1; dv++)
            {
                float wv = dv == 0 ? (1f - f1) : f1;
                cell[axis1] = b1 + dv;

                int cx = cell[0], cy = cell[1], cz = cell[2];
                bool opaque = isOpaqueCell?.Invoke(cx, cy, cz) ?? false;
                if (opaque)
                {
                    opaqueAdjacent++;
                    continue;
                }

                if (!TrySampleCell(cx, cy, cz, lookup, out int sky, out int block))
                    continue;

                float w = MathF.Max(wu * wv, 0.05f);
                skySum += sky * w;
                blockSum += block * w;
                weightSum += w;
            }
        }

        float sky01, block01;
        if (weightSum > 0f)
        {
            sky01 = Math.Clamp((skySum / weightSum) / 15f, 0f, 1f);
            block01 = Math.Clamp((blockSum / weightSum) / 15f, 0f, 1f);
        }
        else
        {
            // Fallback to direct cell lookup if all 4 tangent neighbors were opaque or unloaded
            int fx = (int)MathF.Floor(gx);
            int fy = (int)MathF.Floor(gy);
            int fz = (int)MathF.Floor(gz);
            if (TrySampleCell(fx, fy, fz, lookup, out int sky, out int block))
            {
                sky01 = sky / 15f;
                block01 = block / 15f;
            }
            else
            {
                sky01 = 1f;
                block01 = 0f;
            }
        }

        // Voxel corner AO: each solid neighbor in the surface plane softly darkens crevices
        float ao = isOpaqueCell is null ? 1f : Math.Clamp(1.0f - (opaqueAdjacent * 0.105f), 0.58f, 1.0f);
        return new VoxelLightSample(sky01, block01, ao);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TrySampleCell(
        int cellX,
        int cellY,
        int cellZ,
        Func<OctreeChunkCoord, ChunkLightVolume?> lookup,
        out int sky,
        out int block)
    {
        int chunkX = FloorDiv(cellX, Resolution);
        int chunkY = FloorDiv(cellY, Resolution);
        int chunkZ = FloorDiv(cellZ, Resolution);
        var vol = lookup(new OctreeChunkCoord(chunkX, chunkY, chunkZ));
        if (vol is null)
        {
            sky = 0;
            block = 0;
            return false;
        }

        int lx = cellX - (chunkX * Resolution);
        int ly = cellY - (chunkY * Resolution);
        int lz = cellZ - (chunkZ * Resolution);
        int raw = vol.GetRaw(Index(lx, ly, lz));
        sky = (raw >> 4) & 0x0F;
        block = raw & 0x0F;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int FloorDiv(int a, int b)
    {
        int q = a / b;
        int r = a % b;
        if (r != 0 && ((a < 0) ^ (b < 0)))
            q--;
        return q;
    }
}
