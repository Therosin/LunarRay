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

using System.Buffers;
using LunarRay.Core.Renderer;

namespace LunarRay.Core.World;

public static class OctreeBiomeTerrainGenerator
{
    public const float DefaultLegacySeaLevel = 6.0f;
    public const float WaterSurfaceRecess = 0.12f;

    public static int WorldHeight { get; set; } = 64;
    public static float SeaLevel { get; set; } = DefaultLegacySeaLevel;
    public static float WaterSurfaceY => SeaLevel - WaterSurfaceRecess;

    public static void ConfigureWorldScale(int worldHeight, float? seaLevelOverride = null)
    {
        int clampedHeight = Math.Clamp(worldHeight, 128, 512);
        float targetSea = seaLevelOverride.HasValue
            ? Math.Clamp(seaLevelOverride.Value, 4f, clampedHeight - 32f)
            : MathF.Floor(clampedHeight / 3f);

        bool changed = WorldHeight != clampedHeight || MathF.Abs(SeaLevel - targetSea) > 0.01f;
        WorldHeight = clampedHeight;
        SeaLevel = targetSea;
        if (changed)
        {
            BiomeMacroWorld.ClearCache();
            CaveMacroWorld.ClearCache();
        }
    }

    private enum NodeOccupancy
    {
        Mixed = 0,
        Empty = 1,
        Solid = 2,
        Water = 3,
        Surface = 4,
    }

    private readonly record struct LayeredVoxelSpec(
        string BlockId,
        string? ResourceId,
        string? CoverId,
        string LegacyMaterial,
        bool OresEnabled = false);

    /// <summary>
    /// Pre-sampled 2D height & biome column cache for a single octree volume.
    /// </summary>
    internal sealed class TerrainColumnCache
    {
        // Raised from 512: a radius-24 streaming ring touches ~1800 columns; 4096 avoids thrashing.
        // Tradeoff: each cached ColumnSampleCache holds two dense height grids for its chunk volume,
        // so memory scales with distinct columns retained; 4096 is bounded and still modest.
        private const int Capacity = 4096;
        private readonly Dictionary<(int X, int Z, int Size), Lazy<ColumnSampleCache>> _columns = new();
        private readonly Queue<(int X, int Z, int Size)> _insertionOrder = new();

        public ColumnSampleCache GetOrAdd(int x, int z, int size, Func<ColumnSampleCache> create)
        {
            Lazy<ColumnSampleCache>? column;
            var key = (x, z, size);
            lock (_columns)
            {
                if (!_columns.TryGetValue(key, out column))
                {
                    if (_columns.Count == Capacity)
                    {
                        var evictedKey = _insertionOrder.Dequeue();
                        if (_columns.TryGetValue(evictedKey, out var evicted))
                            evicted.Value?.Dispose();
                        _columns.Remove(evictedKey);
                    }
                    column = new Lazy<ColumnSampleCache>(create);
                    _columns.Add(key, column);
                    _insertionOrder.Enqueue(key);
                }
            }
            try
            {
                return column.Value;
            }
            catch
            {
                lock (_columns)
                {
                    if (_columns.TryGetValue(key, out var failed) && failed == column)
                        _columns[key] = new Lazy<ColumnSampleCache>(create);
                }
                throw;
            }
        }
    }

    internal sealed class ColumnSampleCache
    {
        public readonly int OriginX;
        public readonly int OriginZ;
        public readonly int WorldSize;
        public readonly int CornerStride;
        public readonly int Seed;
        public readonly IBiomeProvider Provider;
        public readonly IReadOnlyDictionary<string, BiomeAssetDefinition> Catalog;
        public readonly TemplateCatalog Templates;
        public readonly StampCatalog? Stamps;
        public readonly float[] CornerHeights;
        public readonly float[] CenterHeights;
        public readonly string[] CenterBiomes;
        public readonly string[] CenterSymbols;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(int X, int Y, int Z), string?> _oreCache = new();

        public ColumnSampleCache(
            int originX,
            int originZ,
            int worldSize,
            int seed,
            IBiomeProvider provider,
            IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
            TemplateCatalog templateCatalog,
            StampCatalog? stampCatalog,
            Func<float, float, float>? heightSampler = null,
            float terrainQuantizationLevel = 0f,
            bool geometryCleanup = true,
            float geometryCleanupStrength = 1f,
            bool allocateBiomeData = true)
        {
            Func<float, float, float> sampleHeight = heightSampler ?? ((x, z) => BiomeMacroWorld.SampleTerrain(
                x, z, seed, provider, catalog, templateCatalog, stampCatalog).Height);
            float quantization = terrainQuantizationLevel > EditableOctreeWorld.GeometrySnapTolerance
                ? terrainQuantizationLevel
                : EditableOctreeWorld.GeometrySnapTolerance;

            OriginX = originX;
            OriginZ = originZ;
            WorldSize = worldSize;
            Seed = seed;
            Provider = provider;
            Catalog = catalog;
            Templates = templateCatalog;
            Stamps = stampCatalog;
            CornerStride = worldSize + 1;
            var pool = ArrayPool<float>.Shared;
            CornerHeights = pool.Rent(CornerStride * CornerStride);
            CenterHeights = pool.Rent(worldSize * worldSize);
            if (allocateBiomeData)
            {
                CenterBiomes = new string[worldSize * worldSize];
                CenterSymbols = new string[worldSize * worldSize];
            }
            else
            {
                CenterBiomes = Array.Empty<string>();
                CenterSymbols = Array.Empty<string>();
            }

            for (int lz = 0; lz <= worldSize; lz++)
            {
                int row = lz * CornerStride;
                float wz = originZ + lz;
                for (int lx = 0; lx <= worldSize; lx++)
                    CornerHeights[row + lx] = QuantizeTerrainHeight(sampleHeight(originX + lx, wz), quantization);
            }

            for (int lz = 0; lz < worldSize; lz++)
            {
                int row = lz * worldSize;
                float wz = originZ + lz + 0.5f;
                for (int lx = 0; lx < worldSize; lx++)
                {
                    var sample = BiomeMacroWorld.SampleTerrain(
                        originX + lx + 0.5f,
                        wz,
                        seed,
                        provider,
                        catalog,
                        templateCatalog,
                        stampCatalog);
                    int idx = row + lx;
                    CenterHeights[idx] = QuantizeTerrainHeight(
                        heightSampler is null ? sample.Height : heightSampler(originX + lx + 0.5f, wz),
                        quantization);
                    if (CenterBiomes.Length > 0)
                    {
                        CenterBiomes[idx] = sample.BiomeName;
                        CenterSymbols[idx] = sample.Symbol;
                    }
                }
            }

            if (quantization > 1f && quantization < worldSize)
                ApplyCoarseTerrainQuantization(worldSize, quantization);

            if (geometryCleanup && geometryCleanupStrength > 0f)
                CleanupTerrainGeometry(sampleHeight, quantization, geometryCleanupStrength);
        }

        public void Dispose()
        {
            var pool = ArrayPool<float>.Shared;
            if (CornerHeights.Length > 0)
                pool.Return(CornerHeights);
            if (CenterHeights.Length > 0)
                pool.Return(CenterHeights);
        }

        /// <summary>
        /// Bounded heightfield cleanup after sampling and generation quantization, before octree
        /// construction. Three cheap local operations over a 3x3 structuring element:
        /// <list type="number">
        /// <item>Morphological opening removes isolated protrusions: erode then dilate, accepted
        /// only where the protrusion is no taller than the tolerance.</item>
        /// <item>Morphological closing fills small notches and depressions: dilate then erode,
        /// accepted only where the depression is no deeper than the tolerance.</item>
        /// <item>Local planar fitting consolidates coherent slopes: a 3x3 window is accepted as a
        /// plane only when every sample lies within tolerance of the fitted plane, in which case the
        /// centre snaps onto it. A plane is unchanged by either morphological operator, so genuine
        /// slopes, ridges and cliffs survive.</item>
        /// </list>
        /// The tolerance scales with the generation quantum (at Q1 it may remove one-unit spikes,
        /// which is exactly the artefact being targeted). The neighbourhood is padded by three rings
        /// re-sampled from the deterministic world-space height function, and every stage also runs
        /// one ring past the chunk's own corners: opening + closing need a two-cell radius, the
        /// planar fit needs one more so the neighbour sharing a corner reads the same cleaned
        /// values. Otherwise the same world position can be cleaned differently on each side of a
        /// chunk boundary. One pass, every change bounded by the tolerance.
        /// </summary>
        /// <summary>3x3 erosion (minimum) or dilation (maximum); borders are copied unchanged.</summary>
        private static void Morph(float[] source, float[] target, int stride, bool minimum)
        {
            int cells = stride * stride;
            Array.Copy(source, target, cells);
            for (int z = 1; z < stride - 1; z++)
            {
                for (int x = 1; x < stride - 1; x++)
                {
                    int i = (z * stride) + x;
                    float value = source[i];
                    for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        float sample = source[i + (dz * stride) + dx];
                        value = minimum ? MathF.Min(value, sample) : MathF.Max(value, sample);
                    }
                    target[i] = value;
                }
            }
        }

        private void CleanupTerrainGeometry(Func<float, float, float> sampleHeight, float quantum, float strength)
        {
            float tolerance = strength * (0.35f + (0.65f * MathF.Max(quantum, 0f)));
            const int pad = 3;
            int stride = CornerStride + (pad * 2);
            int cells = stride * stride;
            var pool = ArrayPool<float>.Shared;
            var padded = pool.Rent(cells);
            var eroded = pool.Rent(cells);
            var opened = pool.Rent(cells);
            var dilated = pool.Rent(cells);
            var closed = pool.Rent(cells);
            var cleaned = pool.Rent(cells);
            var stable = pool.Rent(cells);
            try
            {
                for (int z = 0; z < CornerStride; z++)
                    Array.Copy(CornerHeights, z * CornerStride, padded, ((z + pad) * stride) + pad, CornerStride);

                int coarseBlock = quantum > 1f && quantum < WorldSize ? CoarseBlockSize(WorldSize, quantum) : 1;
                // The halo must use the same coarse reconstruction as the neighbouring interior,
                // not just the raw quantized sampler.
                for (int z = 0; z < stride; z++)
                {
                    for (int x = 0; x < stride; x++)
                    {
                        if (x >= pad && x < pad + CornerStride && z >= pad && z < pad + CornerStride)
                            continue;
                        padded[(z * stride) + x] = SampleQuantizedHeight(x - pad, z - pad);
                    }
                }

                float SampleQuantizedHeight(int lx, int lz)
                {
                    if (coarseBlock < 2)
                        return QuantizeTerrainHeight(sampleHeight(OriginX + lx, OriginZ + lz), quantum);

                    // Floor rather than truncate: the extended lattice includes negative coordinates.
                    int cx = (int)MathF.Floor(lx / (float)coarseBlock) * coarseBlock;
                    int cz = (int)MathF.Floor(lz / (float)coarseBlock) * coarseBlock;
                    float h00 = QuantizeTerrainHeight(sampleHeight(OriginX + cx, OriginZ + cz), quantum);
                    float h10 = QuantizeTerrainHeight(sampleHeight(OriginX + cx + coarseBlock, OriginZ + cz), quantum);
                    float h01 = QuantizeTerrainHeight(sampleHeight(OriginX + cx, OriginZ + cz + coarseBlock), quantum);
                    float h11 = QuantizeTerrainHeight(sampleHeight(OriginX + cx + coarseBlock, OriginZ + cz + coarseBlock), quantum);
                    return Bilerp(h00, h10, h01, h11, (lx - cx) / (float)coarseBlock, (lz - cz) / (float)coarseBlock);
                }

                Array.Copy(padded, cleaned, cells);

                Morph(padded, eroded, stride, minimum: true);
                Morph(eroded, opened, stride, minimum: false);
                Morph(padded, dilated, stride, minimum: false);
                Morph(dilated, closed, stride, minimum: true);

                // The planar fit below reads a 3x3 window, so the ring just outside the chunk has to
                // hold cleaned values too: at a shared corner the neighbour reads those same world
                // positions as its own interior. Pad = 3 keeps opened/closed valid one ring out.
                for (int z = pad - 1; z <= pad + CornerStride; z++)
                {
                    for (int x = pad - 1; x <= pad + CornerStride; x++)
                    {
                        int i = (z * stride) + x;
                        float raw = padded[i];
                        // Opening can only lower a protrusion; closing can only raise a notch.
                        if (raw - opened[i] <= tolerance && opened[i] < raw)
                            cleaned[i] = opened[i];
                        if (closed[i] - cleaned[i] <= tolerance && closed[i] > cleaned[i])
                            cleaned[i] = closed[i];
                    }
                }

                // Local planar fitting: accept a 3x3 window as a plane only if all nine samples agree
                // with the least-squares plane, then move the centre onto it. The window is read from a
                // snapshot so the result cannot depend on iteration order (an in-place pass would make
                // shared corners differ between chunks).
                Array.Copy(cleaned, stable, cells);
                for (int z = pad; z < pad + CornerStride; z++)
                {
                    for (int x = pad; x < pad + CornerStride; x++)
                    {
                        int i = (z * stride) + x;
                        float mean = 0f, gx = 0f, gz = 0f;
                        for (int dz = -1; dz <= 1; dz++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            float h = stable[i + (dz * stride) + dx];
                            mean += h;
                            gx += h * dx;
                            gz += h * dz;
                        }
                        mean /= 9f;
                        gx /= 6f;
                        gz /= 6f;
                        bool planar = true;
                        for (int dz = -1; dz <= 1 && planar; dz++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            float predicted = mean + (gx * dx) + (gz * dz);
                            if (MathF.Abs(stable[i + (dz * stride) + dx] - predicted) > tolerance)
                            {
                                planar = false;
                                break;
                            }
                        }
                        if (planar)
                        {
                            // The least-squares plane value at the centre is the window mean. When the
                            // sample already lies on that plane -- notably the bilerp of a coarse
                            // generation lattice -- leave it untouched. Snapping it to the full quantum
                            // would step an already-exact slope and prevent the intended cell collapse.
                            if (MathF.Abs(mean - stable[i]) <= 1e-3f)
                                continue;
                            // Stay on the quantization lattice. A fractional mean here is what produced
                            // sub-quantum side walls (thin dark strips) once occupancy stayed quantum
                            // aligned; rounding keeps every shared corner on the same grid as the
                            // sampler while still consolidating the slope.
                            float grid = MathF.Max(quantum, 1e-4f);
                            float candidate = MathF.Round(mean / grid) * grid;
                            // Opening/closing has already moved this sample; bound the net change against
                            // the original to keep the whole cleanup within one tolerance.
                            if (MathF.Abs(candidate - padded[i]) <= tolerance)
                                cleaned[i] = candidate;
                            else
                                cleaned[i] = padded[i];
                        }
                    }
                }

                for (int z = 0; z < CornerStride; z++)
                    Array.Copy(cleaned, ((z + pad) * stride) + pad, CornerHeights, z * CornerStride, CornerStride);

                // Centre heights drive occupancy; corners drive the rendered patch. Make the centre the
                // bilinear value of its corners when the two agree within tolerance, so a cell is never
                // classified solid against a surface that its own corners do not describe.
                for (int z = 0; z < WorldSize; z++)
                {
                    int row = z * WorldSize;
                    int cornerRow = z * CornerStride;
                    for (int x = 0; x < WorldSize; x++)
                    {
                        float cornerAverage = 0.25f * (
                            CornerHeights[cornerRow + x] + CornerHeights[cornerRow + x + 1]
                            + CornerHeights[cornerRow + CornerStride + x] + CornerHeights[cornerRow + CornerStride + x + 1]);
                        if (MathF.Abs(CenterHeights[row + x] - cornerAverage) <= tolerance)
                            CenterHeights[row + x] = cornerAverage;
                    }
                }
            }
            finally
            {
                pool.Return(stable);
                pool.Return(cleaned);
                pool.Return(closed);
                pool.Return(dilated);
                pool.Return(opened);
                pool.Return(eroded);
                pool.Return(padded);
            }
        }

        private static int CoarseBlockSize(int worldSize, float quantizationLevel)
        {
            int block = 1 << (int)MathF.Floor(MathF.Log2(quantizationLevel));
            while (block > 1 && (block > worldSize || (worldSize % block) != 0))
                block >>= 1;
            return block;
        }

        private static float Bilerp(float h00, float h10, float h01, float h11, float tx, float tz)
        {
            float h0 = h00 + ((h10 - h00) * tx);
            float h1 = h01 + ((h11 - h01) * tx);
            return h0 + ((h1 - h0) * tz);
        }

        private void ApplyCoarseTerrainQuantization(int worldSize, float quantizationLevel)
        {
            // Deliberate pre-collapse terrain quality dial. Heights are reconstructed from a
            // coarser vertex grid so that Q-sized cells are genuinely planar and can collapse,
            // instead of merely rounding each 1m sample into non-representable steps.
            int block = CoarseBlockSize(worldSize, quantizationLevel);
            if (block < 2)
                return;

            int vertices = (worldSize / block) + 1;
            var vertexHeights = ArrayPool<float>.Shared.Rent(vertices * vertices);
            try
            {
                for (int vz = 0; vz < vertices; vz++)
                {
                    for (int vx = 0; vx < vertices; vx++)
                    {
                        int fineX = vx * block;
                        int fineZ = vz * block;
                        vertexHeights[(vz * vertices) + vx] = CornerHeights[(fineZ * CornerStride) + fineX];
                    }
                }

                for (int lz = 0; lz <= worldSize; lz++)
                {
                    int cz = Math.Min(lz / block, vertices - 2);
                    float tz = (lz - (cz * block)) / (float)block;
                    int row = lz * CornerStride;
                    for (int lx = 0; lx <= worldSize; lx++)
                    {
                        int cx = Math.Min(lx / block, vertices - 2);
                        float tx = (lx - (cx * block)) / (float)block;
                        float h00 = vertexHeights[(cz * vertices) + cx];
                        float h10 = vertexHeights[(cz * vertices) + cx + 1];
                        float h01 = vertexHeights[((cz + 1) * vertices) + cx];
                        float h11 = vertexHeights[((cz + 1) * vertices) + cx + 1];
                        CornerHeights[row + lx] = Bilerp(h00, h10, h01, h11, tx, tz);
                    }
                }

                for (int lz = 0; lz < worldSize; lz++)
                {
                    float worldTz = (lz + 0.5f) / block;
                    int cz = Math.Min((int)MathF.Floor(worldTz), vertices - 2);
                    float tz = worldTz - cz;
                    int row = lz * worldSize;
                    for (int lx = 0; lx < worldSize; lx++)
                    {
                        float worldTx = (lx + 0.5f) / block;
                        int cx = Math.Min((int)MathF.Floor(worldTx), vertices - 2);
                        float tx = worldTx - cx;
                        float h00 = vertexHeights[(cz * vertices) + cx];
                        float h10 = vertexHeights[(cz * vertices) + cx + 1];
                        float h01 = vertexHeights[((cz + 1) * vertices) + cx];
                        float h11 = vertexHeights[((cz + 1) * vertices) + cx + 1];
                        CenterHeights[row + lx] = Bilerp(h00, h10, h01, h11, tx, tz);
                    }
                }
            }
            finally
            {
                ArrayPool<float>.Shared.Return(vertexHeights);
            }
        }

        public string? GetOreResource(int x, int y, int z, int seed)
            => _oreCache.GetOrAdd((x, y, z), key => SampleOreResource(key.X, key.Y, key.Z, seed));

        private static float QuantizeTerrainHeight(float height, float quantum)
            => quantum <= EditableOctreeWorld.GeometrySnapTolerance
                ? EditableOctreeWorld.SnapWorldCoordinate(height)
                : MathF.Round(height / quantum) * quantum;

        public float GetCornerHeight(int worldX, int worldZ)
        {
            int lx = Math.Clamp(worldX - OriginX, 0, WorldSize);
            int lz = Math.Clamp(worldZ - OriginZ, 0, WorldSize);
            return CornerHeights[(lz * CornerStride) + lx];
        }

        public float GetCenterHeight(int worldX, int worldZ)
        {
            int lx = Math.Clamp(worldX - OriginX, 0, WorldSize - 1);
            int lz = Math.Clamp(worldZ - OriginZ, 0, WorldSize - 1);
            return CenterHeights[(lz * WorldSize) + lx];
        }

        public (string BiomeName, string Symbol, float Height) GetCenterSample(int worldX, int worldZ)
        {
            int lx = Math.Clamp(worldX - OriginX, 0, WorldSize - 1);
            int lz = Math.Clamp(worldZ - OriginZ, 0, WorldSize - 1);
            int idx = (lz * WorldSize) + lx;
            return (CenterBiomes[idx], CenterSymbols[idx], CenterHeights[idx]);
        }

        public float EstimateSlope(int worldX, int worldZ)
        {
            float h00 = GetCornerHeight(worldX, worldZ);
            float h10 = GetCornerHeight(worldX + 1, worldZ);
            float h01 = GetCornerHeight(worldX, worldZ + 1);
            float h11 = GetCornerHeight(worldX + 1, worldZ + 1);
            float minH = MathF.Min(MathF.Min(h00, h10), MathF.Min(h01, h11));
            float maxH = MathF.Max(MathF.Max(h00, h10), MathF.Max(h01, h11));
            return maxH - minH;
        }

        public (float MinHeight, float MaxHeight) SampleHeightRange(int minX, int minZ, int maxX, int maxZ)
        {
            int lx0 = Math.Clamp(minX - OriginX, 0, WorldSize);
            int lz0 = Math.Clamp(minZ - OriginZ, 0, WorldSize);
            int lx1 = Math.Clamp(maxX - OriginX, 0, WorldSize);
            int lz1 = Math.Clamp(maxZ - OriginZ, 0, WorldSize);

            float minH = float.PositiveInfinity;
            float maxH = float.NegativeInfinity;

            for (int lz = lz0; lz <= lz1; lz++)
            {
                int row = lz * CornerStride;
                for (int lx = lx0; lx <= lx1; lx++)
                {
                    float h = CornerHeights[row + lx];
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                }
            }

            int cx1 = Math.Min(lx1, WorldSize) - 1;
            int cz1 = Math.Min(lz1, WorldSize) - 1;
            for (int lz = lz0; lz <= cz1; lz++)
            {
                int row = lz * WorldSize;
                for (int lx = lx0; lx <= cx1; lx++)
                {
                    float h = CenterHeights[row + lx];
                    if (h < minH) minH = h;
                    if (h > maxH) maxH = h;
                }
            }

            return (minH, maxH);
        }
    }

    public static OctreeBiomeGenerationResult GenerateIntoWorld(
        EditableOctreeWorld world,
        IBiomeProvider biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        OctreeBiomeGenerationSettings settings,
        bool includeCommands = true,
        TemplateCatalog? preloadedTemplates = null,
        bool generateVoxelWater = false,
        StampCatalog? preloadedStamps = null)
        => GenerateIntoWorld(world, biomeProvider, biomeCatalog, settings, includeCommands,
            preloadedTemplates, generateVoxelWater, preloadedStamps, null);

    internal static OctreeBiomeGenerationResult GenerateIntoWorld(
        EditableOctreeWorld world,
        IBiomeProvider biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition> biomeCatalog,
        OctreeBiomeGenerationSettings settings,
        bool includeCommands,
        TemplateCatalog? preloadedTemplates,
        bool generateVoxelWater,
        StampCatalog? preloadedStamps,
        TerrainColumnCache? sharedColumns,
        Func<float, float, float>? heightSampler = null)
    {
        if (world is null) throw new ArgumentNullException(nameof(world));
        if (biomeProvider is null) throw new ArgumentNullException(nameof(biomeProvider));
        if (biomeCatalog is null || biomeCatalog.Count == 0)
            throw new ArgumentException("Biome catalog must not be empty.", nameof(biomeCatalog));

        var templateCatalog = preloadedTemplates ?? TemplateAssetCatalog.LoadFromAssetsVfs();
        var stampCatalog = preloadedStamps ?? BiomeMacroWorld.ActiveStampCatalog;

        int maxDepth = Math.Clamp(settings.TargetDepth, 1, 7);
        int worldSize = 1 << maxDepth;

        ColumnSampleCache CreateColumn() => new(
            settings.OriginX,
            settings.OriginZ,
            worldSize,
            settings.Seed,
            biomeProvider,
            biomeCatalog,
            templateCatalog,
            stampCatalog,
            heightSampler,
            settings.TerrainQuantizationLevel,
            settings.GeometryCleanup,
            settings.GeometryCleanupStrength);
        var cache = sharedColumns?.GetOrAdd(settings.OriginX, settings.OriginZ, worldSize, CreateColumn) ?? CreateColumn();

        var generated = BuildWorldNodeDirect(
            depth: 0,
            minX: settings.OriginX,
            minY: settings.OriginY,
            minZ: settings.OriginZ,
            size: worldSize,
            maxDepth: maxDepth,
            catalog: biomeCatalog,
            cache: cache,
            generateVoxelWater: generateVoxelWater);

        // The aligned tree may now contain sibling groups whose payload and trilinearly
        // reconstructed deformation agree; let the existing collapse mechanism coarsen them.
        LunarRay.Core.World.Content.VoxelModelLoader.CollapseUniformSubtrees(generated.Node);
        world.Root.AdoptGeneratedTree(generated.Node);

        List<IOctreeEditCommand> commandOutput;
        int appliedCount;
        if (includeCommands)
        {
            var commands = new List<IOctreeEditCommand>(Math.Max(64, generated.CommandEquivalentCount));
            EmitCommands(generated.Node, new List<byte>(), commands);
            commandOutput = commands;
            appliedCount = commands.Count;
        }
        else
        {
            commandOutput = new List<IOctreeEditCommand>(0);
            appliedCount = generated.CommandEquivalentCount;
        }

        return new OctreeBiomeGenerationResult(
            commandOutput,
            world.ComputeDeterministicStateHash(),
            appliedCount);
    }

    /// <summary>
    /// Emits the edit-command sequence that reproduces the generated tree exactly. Derived from the
    /// authoritative tree so generation and command replay can never diverge.
    /// </summary>
    private static void EmitCommands(EditableOctreeNode node, List<byte> path, List<IOctreeEditCommand> commands)
    {
        var nodePath = new OctreeNodePath(path);

        if (node.IsInternal)
        {
            commands.Add(new SubdivideNodeCommand(nodePath));
            for (byte i = 0; i < 8; i++)
            {
                path.Add(i);
                EmitCommands(node.GetChildOrThrow(i), path, commands);
                path.RemoveAt(path.Count - 1);
            }
            return;
        }

        if (node.LeafState != OctreeCellState.Solid)
            return;

        commands.Add(new SetLeafStateCommand(nodePath, OctreeCellState.Solid));
        commands.Add(new SetBlockLayersCommand(
            nodePath,
            node.BlockId,
            node.ResourceId,
            node.CoverId,
            node.EffectId,
            node.FluidLevel,
            node.SubmergedFluidId));

        for (int f = 0; f < 6; f++)
        {
            var material = node.GetStoredFaceMaterial((OctreeFace)f);
            if (material is not null)
                commands.Add(new SetFaceMaterialCommand(nodePath, (OctreeFace)f, material, storedValue: true));
        }

        for (int c = 0; c < 8; c++)
        {
            var corner = (OctreeCorner)c;
            var delta = node.GetCornerDisplacement(corner);
            if (delta != System.Numerics.Vector3.Zero)
                commands.Add(new CornerDisplacementCommand(nodePath, corner, delta));
        }
    }

    private static GeneratedNodeResult BuildWorldNodeDirect(
        int depth,
        int minX,
        int minY,
        int minZ,
        int size,
        int maxDepth,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        ColumnSampleCache cache,
        bool generateVoxelWater,
        bool parentCaveFree = false)
    {
        int maxX = minX + size;
        int maxY = minY + size;
        int maxZ = minZ + size;

        if (depth >= maxDepth)
            return BuildUnitLeaf(minX, minY, minZ, maxX, maxY, maxZ, catalog, cache, generateVoxelWater);

        // The envelope only proves *possible* intersection. When it reports a possibility, evaluate
        // the actual cave network at cell resolution; a cave-free cell may still be emitted coarsely.
        bool caveFree = parentCaveFree
            || !CaveMacroWorld.MayContainCave(
                minX, minY, minZ, maxX, maxY, maxZ,
                cache.Seed, cache.Provider, cache.Catalog, cache.Templates, cache.Stamps)
            || IsCellCaveFree(minX, minY, minZ, maxX, maxY, maxZ, cache);

        if (caveFree)
        {
            var occupancy = ClassifyNodeOccupancy(
                minX, minY, minZ, maxX, maxY, maxZ,
                catalog, cache, generateVoxelWater,
                out var spec, out var submergedFluidId);

            switch (occupancy)
            {
                case NodeOccupancy.Empty:
                    return new GeneratedNodeResult(new EditableOctreeNode(OctreeCellState.Empty), 0);

                case NodeOccupancy.Water:
                    return BuildWaterLeafNode();

                case NodeOccupancy.Solid:
                    return BuildSolidLeafNode(minX, minY, minZ, maxX, maxY, maxZ, cache, spec, includeSurfaceShaping: false, submergedFluidId: null);

                case NodeOccupancy.Surface:
                    return BuildSolidLeafNode(minX, minY, minZ, maxX, maxY, maxZ, cache, spec, includeSurfaceShaping: true, submergedFluidId: submergedFluidId);
            }
        }

        var children = new EditableOctreeNode[8];
        int totalCount = 1;
        int childSize = size / 2;
        for (byte child = 0; child < 8; child++)
        {
            int cx = minX + (((child & 1) != 0) ? childSize : 0);
            int cy = minY + (((child & 2) != 0) ? childSize : 0);
            int cz = minZ + (((child & 4) != 0) ? childSize : 0);

            var childResult = BuildWorldNodeDirect(
                depth + 1,
                cx,
                cy,
                cz,
                childSize,
                maxDepth,
                catalog,
                cache,
                generateVoxelWater,
                parentCaveFree: caveFree);

            children[child] = childResult.Node;
            totalCount += childResult.CommandEquivalentCount;
        }

        return new GeneratedNodeResult(EditableOctreeNode.CreateGeneratedBranch(children), totalCount);
    }

    /// <summary>
    /// Exact cave containment for one candidate cell: evaluates the cave network at unit-cell
    /// resolution using the same rule as <see cref="BuildUnitLeaf"/>, short-circuiting on the first
    /// carved (or fluid-bearing) cell. A cave-free result means the cell can be represented coarsely.
    /// </summary>
    private static bool IsCellCaveFree(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache)
    {
        for (int z = minZ; z < maxZ; z++)
        {
            for (int x = minX; x < maxX; x++)
            {
                float centerHeight = cache.GetCenterHeight(x, z);
                int top = Math.Min(maxY, (int)MathF.Ceiling(centerHeight));
                for (int y = minY; y < top; y++)
                {
                    var cave = CaveMacroWorld.EvaluateCave(
                        x + 0.5f,
                        y + 0.5f,
                        z + 0.5f,
                        centerHeight,
                        cache.Seed,
                        cache.Provider,
                        cache.Catalog,
                        cache.Templates,
                        cache.Stamps);
                    if (cave.IsCarved || cave.FluidId is not null)
                        return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Emits one max-depth cell. This is the ground truth that the coarser classifications must
    /// agree with; the cell's payload is resolved exactly as it would have been at full resolution.
    /// </summary>
    private static GeneratedNodeResult BuildUnitLeaf(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        ColumnSampleCache cache,
        bool generateVoxelWater)
    {
        float centerHeight = cache.GetCenterHeight(minX, minZ);
        bool baseSolid = minY < centerHeight;
        CaveSample cave = baseSolid
            ? CaveMacroWorld.EvaluateCave(
                minX + 0.5f,
                minY + 0.5f,
                minZ + 0.5f,
                centerHeight,
                cache.Seed,
                cache.Provider,
                cache.Catalog,
                cache.Templates,
                cache.Stamps)
            : default;
        bool leafSolid = baseSolid && !cave.IsCarved;

        if (!leafSolid)
        {
            if (generateVoxelWater)
            {
                string? fluidId = ResolvePostCaveFluid(baseSolid, minY, centerHeight, cave);
                if (fluidId is not null)
                    return BuildFluidLeafNode(fluidId);
            }
            return new GeneratedNodeResult(new EditableOctreeNode(OctreeCellState.Empty), 0);
        }

        bool isSurface = centerHeight <= maxY && centerHeight > minY;
        string? submergedFluid = (generateVoxelWater && isSurface && minY < SeaLevel && HasSubmergedTopCorner(minX, minY, minZ, maxX, maxY, maxZ, cache))
            ? "water"
            : null;

        int midX = minX + ((maxX - minX) / 2);
        int midZ = minZ + ((maxZ - minZ) / 2);
        var sample = cache.GetCenterSample(midX, midZ);
        float slope = (maxX - minX) <= 1 ? cache.EstimateSlope(minX, minZ) : 0f;
        var spec = ResolveLayeredVoxel(catalog, sample.BiomeName, sample.Height, midX, minY, maxY, midZ, slope, isSurface, cache.Seed);

        var generated = BuildSolidLeafNode(minX, minY, minZ, maxX, maxY, maxZ, cache, spec, includeSurfaceShaping: false, submergedFluidId: submergedFluid);
        int count = generated.CommandEquivalentCount;

        if (isSurface)
            count += ApplyTopCornerDisplacementsDirect(generated.Node, minX, minY, minZ, maxX, maxY, maxZ, cache);

        return new GeneratedNodeResult(generated.Node, count);
    }

    private static int ApplyTopCornerDisplacementsDirect(
        EditableOctreeNode node,
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache)
    {
        int count = 0;
        count += ApplyTopCorner(OctreeCorner.TopLeftFront, minX, minZ);
        count += ApplyTopCorner(OctreeCorner.TopRightFront, maxX, minZ);
        count += ApplyTopCorner(OctreeCorner.TopLeftBack, minX, maxZ);
        count += ApplyTopCorner(OctreeCorner.TopRightBack, maxX, maxZ);
        return count;

        int ApplyTopCorner(OctreeCorner corner, int x, int z)
        {
            float h = cache.GetCornerHeight(x, z);
            float deltaY = ComputeTopCornerDelta(h, minY, maxY);
            if (MathF.Abs(deltaY) < 0.01f)
                return 0;

            node.AddCornerDisplacement(corner, new System.Numerics.Vector3(0f, deltaY, 0f));
            return 1;
        }
    }

    private static float ComputeTopCornerDelta(float sampledHeight, int minY, int maxY)
    {
        float target = Math.Clamp(sampledHeight, minY, maxY);
        float cellSize = Math.Max(1, maxY - minY);
        float raw = target - maxY;
        // The target is already on the world-space alignment grid. Allow the corner to reach the
        // cell boundary (a genuinely zero-height wedge); the mesher omits zero-area regions.
        return Math.Clamp(raw / cellSize, -1f, 0f);
    }

    private static LayeredVoxelSpec ResolveLayeredVoxel(
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        string biomeName,
        float surfaceHeight,
        int worldX,
        int minY,
        int maxY,
        int worldZ,
        float slope,
        bool isExposedSurface,
        int seed,
        float seaLevel = float.NaN,
        int worldHeight = 0)
    {
        if (float.IsNaN(seaLevel))
            seaLevel = SeaLevel;
        if (worldHeight == 0)
            worldHeight = WorldHeight;
        BiomeAssetDefinition? biome = null;
        if (!catalog.TryGetValue(biomeName, out biome))
        {
            foreach (var kv in catalog)
            {
                if (string.Equals(kv.Key, biomeName, StringComparison.OrdinalIgnoreCase))
                {
                    biome = kv.Value;
                    break;
                }
            }
        }

        string baseBiomeMat = string.IsNullOrWhiteSpace(biome?.Material) ? "grass" : biome.Material.Trim();
        float depthBelowSurface = surfaceHeight - maxY;

        // 1. Deep underground strata -> Stone (with dynamic ore Resources!)
        if (depthBelowSurface >= 3.0f)
        {
            string? ore = SampleOreResource(worldX, minY, worldZ, seed);
            return new LayeredVoxelSpec("stone", ore, null, "stone", OresEnabled: true);
        }

        // 2. Sub-surface layer -> Sand only near/below sea level, Dirt inland
        if (depthBelowSurface >= 0.8f)
        {
            if (surfaceHeight <= seaLevel + 1.2f)
                return new LayeredVoxelSpec("sand", null, null, "sand");
            return new LayeredVoxelSpec("dirt", null, null, "dirt");
        }

        // 3. Data-driven CryEngine-style SurfaceLayers (height band + slope band + smooth noise mask)
        if (biome is not null && biome.SurfaceLayers is { Count: > 0 })
        {
            var matched = EvaluateSurfaceLayers(biome, surfaceHeight, worldX, minY, worldZ, slope, isExposedSurface, seed, seaLevel);
            if (matched.HasValue)
                return matched.Value;
        }

        // 4. Fallback defaults for biomes that omit explicit surfaceLayers
        float snowNoise = ((SmoothNoise2D(worldX * 0.022f, worldZ * 0.022f, seed ^ 0x4E35F1A) * 2f) - 1f) * 5.0f
                        + ((SmoothNoise2D(worldX * 0.075f, worldZ * 0.075f, seed ^ 0x19B7C4D) * 2f) - 1f) * 1.8f;
        bool isArctic = string.Equals(biome?.Category, "Arctic", StringComparison.OrdinalIgnoreCase);
        bool isAlpine = string.Equals(biome?.Category, "Alpine", StringComparison.OrdinalIgnoreCase);
        float alpineOffset = worldHeight >= 128 ? 46.0f : 20.5f;
        float arcticOffset = worldHeight >= 128 ? 14.0f : 5.0f;
        float baseSnowLine = (isArctic ? (seaLevel + arcticOffset) : (seaLevel + alpineOffset)) + snowNoise;
        float slopeSnowPenalty = MathF.Max(0f, slope - 1.15f) * 14.0f;
        float effectiveSnowLine = baseSnowLine + slopeSnowPenalty;

        float cliffSlopeThreshold = isAlpine ? 1.15f : 1.35f;
        if (slope >= cliffSlopeThreshold)
        {
            string? cliffOre = SampleOreResource(worldX, minY, worldZ, seed);
            string? cliffCover = (isExposedSurface && surfaceHeight >= effectiveSnowLine) ? "snow" : null;
            return new LayeredVoxelSpec("stone", cliffOre, cliffCover, "stone", OresEnabled: true);
        }

        if (surfaceHeight <= seaLevel + 1.15f)
        {
            float gravelNoise = SmoothNoise2D(worldX * 0.11f, worldZ * 0.11f, seed ^ 0x41C64E6D);
            bool gravelPatch = gravelNoise > 0.72f && surfaceHeight < seaLevel - 1.2f;
            string beachBlock = gravelPatch ? "gravel" : "sand";
            return new LayeredVoxelSpec(beachBlock, null, null, beachBlock);
        }

        if (surfaceHeight >= effectiveSnowLine)
        {
            string baseBlock = surfaceHeight >= baseSnowLine + 6.0f ? "stone" : "dirt";
            string? res = baseBlock == "stone" ? SampleOreResource(worldX, minY, worldZ, seed) : null;
            return new LayeredVoxelSpec(baseBlock, res, isExposedSurface ? "snow" : null, "snow", OresEnabled: baseBlock == "stone");
        }

        if (string.Equals(baseBiomeMat, "grass", StringComparison.OrdinalIgnoreCase))
        {
            float dryPatch = SmoothNoise2D(worldX * 0.042f, worldZ * 0.042f, seed ^ 0x6C078965);
            string? cover = isExposedSurface ? (dryPatch > 0.72f ? "dry_grass" : "grass") : null;
            return new LayeredVoxelSpec("dirt", null, cover, "grass");
        }

        return new LayeredVoxelSpec(baseBiomeMat, null, null, baseBiomeMat);
    }

    public readonly record struct BiomeSurfaceBlendSample(
        string? SecondaryTopMaterialKey,
        string? SecondaryCoverId,
        float BlendWeight);

    /// <summary>
    /// Samples the secondary (runner-up) biome's natural surface material and cover across organic biome border zones
    /// using the exact multi-biome weights from IBiomeWeightProvider.
    /// Returns BlendWeight in [0..0.50] with exact 0.50 continuity across both 2-way and 3-way biome borders.
    /// </summary>
    public static BiomeSurfaceBlendSample SampleSecondaryBiomeSurface(
        IBiomeProvider? biomeProvider,
        IReadOnlyDictionary<string, BiomeAssetDefinition>? biomeCatalog,
        float worldX,
        float worldY,
        float worldZ,
        float slope,
        int seed,
        float seaLevel = float.NaN,
        int worldHeight = 0,
        List<BiomeWeight>? scratchWeights = null)
    {
        if (float.IsNaN(seaLevel))
            seaLevel = SeaLevel;
        if (worldHeight == 0)
            worldHeight = WorldHeight;
        if (biomeProvider is not IBiomeWeightProvider weightProvider || biomeCatalog is null || biomeCatalog.Count == 0)
            return default;

        var weights = scratchWeights ?? new List<BiomeWeight>(4);
        weightProvider.GetBiomeWeights(worldX, worldZ, weights);
        if (weights.Count < 2)
            return default;

        float wA = weights[0].Weight;
        float wB = weights[1].Weight;
        // Relative pair ratio guarantees exact 0.50 handoff at both 2-way and 3-way biome junctions
        float pairRatio = wB / MathF.Max(wA + wB, 1e-4f);

        // Keep biome interiors pure (~70%); smoothly crossfade across the ~20-35m border band [0.14..0.50]
        const float startThreshold = 0.14f;
        if (pairRatio <= startThreshold)
            return default;

        float t = Math.Clamp((pairRatio - startThreshold) / (0.50f - startThreshold), 0f, 1f);
        float blendWeight = t * t * (3f - (2f * t)) * 0.50f;
        if (blendWeight <= 0.004f)
            return default;

        int ix = (int)MathF.Floor(worldX);
        int iy = (int)MathF.Floor(worldY);
        int iz = (int)MathF.Floor(worldZ);

        var secondarySpec = ResolveLayeredVoxel(
            biomeCatalog,
            weights[1].BiomeName,
            surfaceHeight: worldY,
            worldX: ix,
            minY: iy,
            maxY: iy + 1,
            worldZ: iz,
            slope: slope,
            isExposedSurface: true,
            seed: seed,
            seaLevel: seaLevel,
            worldHeight: worldHeight);

        string secondaryTopKey = LayeredTextureCompositor.ComposeKey(
            secondarySpec.BlockId,
            secondarySpec.ResourceId,
            secondarySpec.CoverId,
            null,
            OctreeFace.Top);

        return new BiomeSurfaceBlendSample(secondaryTopKey, secondarySpec.CoverId, blendWeight);
    }

    private static LayeredVoxelSpec? EvaluateSurfaceLayers(
        BiomeAssetDefinition biome,
        float surfaceHeight,
        int worldX,
        int minY,
        int worldZ,
        float slope,
        bool isExposedSurface,
        int seed,
        float seaLevel)
    {
        float seaRef = biome.RelativeToSeaLevel ? seaLevel : 0f;
        var layers = biome.SurfaceLayers;

        for (int i = 0; i < layers.Count; i++)
        {
            var layer = layers[i];
            if (layer.MinSlope.HasValue && slope < layer.MinSlope.Value)
                continue;
            if (layer.MaxSlope.HasValue && slope > layer.MaxSlope.Value)
                continue;

            float jitter = 0f;
            if (layer.NoiseJitter > 0.01f)
            {
                float j0 = (SmoothNoise2D(worldX * 0.025f, worldZ * 0.025f, seed ^ (i * 0x2C1B3C6D)) * 2f) - 1f;
                float j1 = (SmoothNoise2D(worldX * 0.08f, worldZ * 0.08f, seed ^ (i * 0x517CC1B7)) * 2f) - 1f;
                jitter = ((j0 * 0.72f) + (j1 * 0.28f)) * layer.NoiseJitter;
            }

            if (layer.MinHeight.HasValue && surfaceHeight < (seaRef + layer.MinHeight.Value + jitter))
                continue;
            if (layer.MaxHeight.HasValue && surfaceHeight > (seaRef + layer.MaxHeight.Value + jitter))
                continue;

            if (layer.NoiseMin.HasValue || layer.NoiseMax.HasValue)
            {
                float scale = MathF.Max(2f, layer.NoiseScale);
                float n = SmoothNoise2D(worldX / scale, worldZ / scale, seed ^ (i * 0x6C078965) ^ 0x1F123BB5);
                if (layer.NoiseMin.HasValue && n < layer.NoiseMin.Value)
                    continue;
                if (layer.NoiseMax.HasValue && n > layer.NoiseMax.Value)
                    continue;
            }

            string blockId = string.IsNullOrWhiteSpace(layer.Block) ? "dirt" : layer.Block.Trim();
            if (layer.StrataBlocks is { Count: > 0 })
            {
                int idx = Math.Abs(minY) % layer.StrataBlocks.Count;
                var strata = layer.StrataBlocks[idx];
                if (!string.IsNullOrWhiteSpace(strata))
                    blockId = strata.Trim();
            }

            string? coverId = (isExposedSurface && !string.IsNullOrWhiteSpace(layer.Cover))
                ? layer.Cover.Trim()
                : null;
            bool layerOres = layer.AllowOres && string.Equals(blockId, "stone", StringComparison.OrdinalIgnoreCase);
            string? ore = layerOres ? SampleOreResource(worldX, minY, worldZ, seed) : null;

            string legacyMat = coverId ?? blockId;
            return new LayeredVoxelSpec(blockId, ore, coverId, legacyMat, OresEnabled: layerOres);
        }

        return null;
    }

    private static float SmoothNoise2D(float x, float z, int seed)
    {
        int x0 = (int)MathF.Floor(x);
        int z0 = (int)MathF.Floor(z);
        float fx = x - x0;
        float fz = z - z0;
        float sx = fx * fx * (3f - (2f * fx));
        float sz = fz * fz * (3f - (2f * fz));

        float v00 = Hash3D01(x0, 0, z0, seed);
        float v10 = Hash3D01(x0 + 1, 0, z0, seed);
        float v01 = Hash3D01(x0, 0, z0 + 1, seed);
        float v11 = Hash3D01(x0 + 1, 0, z0 + 1, seed);

        float a = v00 + ((v10 - v00) * sx);
        float b = v01 + ((v11 - v01) * sx);
        return a + ((b - a) * sz);
    }

    /// <summary>Lowest cluster roll that can produce any resource; below this every unit is null.</summary>
    private const float LowestOreClusterThreshold = 0.885f;

    private static float OreClusterRoll(int clusterX, int clusterY, int clusterZ, int seed)
        => Hash3D01(clusterX, clusterY, clusterZ, seed ^ 0x2C1B3C6D);

    private static string? SampleOreResource(int x, int y, int z, int seed)
    {
        // Coherent 2x2x2 pocket clusters so veins appear naturally on cliff faces and underground
        float r = OreClusterRoll(x >> 1, y >> 1, z >> 1, seed);
        float fine = Hash3D01(x, y, z, seed ^ 0x517CC1B7);

        if (r > 0.965f && fine > 0.35f)
            return y <= 10 ? "gold" : "iron";
        if (r > 0.925f && fine > 0.30f)
            return "copper";
        if (r > 0.885f && fine > 0.30f)
            return "coal";
        return null;
    }

    private static float Hash3D01(int x, int y, int z, int seed)
    {
        unchecked
        {
            uint h = (uint)(x * 374761393) ^ (uint)(y * 668265263) ^ (uint)(z * 2147483647) ^ (uint)seed;
            h ^= h >> 13;
            h *= 1274126177u;
            h ^= h >> 16;
            return (h & 0x00FFFFFFu) / 16777215f;
        }
    }

    /// <summary>
    /// Classifies a cell for coarse emission. A cell may become one authoritative leaf only when the
    /// geometry it represents is exact within tolerance (bilinear top through the four corner
    /// displacements), no cave can carve it, and its body material is uniform over the cell volume
    /// and footprint. Exposure alone never forces subdivision; non-planar geometry and heterogeneous
    /// material/resource data do.
    /// </summary>
    private static NodeOccupancy ClassifyNodeOccupancy(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        ColumnSampleCache cache,
        bool generateVoxelWater,
        out LayeredVoxelSpec spec,
        out string? submergedFluidId)
    {
        spec = default;
        submergedFluidId = null;

        var (minHeight, maxHeight) = cache.SampleHeightRange(minX, minZ, maxX, maxZ);

        const float emptyMargin = 0.5f;
        const float surfaceEpsilon = 1e-3f;

        if (maxHeight < (minY - emptyMargin))
        {
            // Keep the top water surface layer (SeaLevel-1..SeaLevel) subdivided to maxDepth
            // so water surfaces and shoreline fluid simulation stay uniform and seam-free.
            if (generateVoxelWater && maxY <= SeaLevel - 1f)
                return NodeOccupancy.Water;
            if (!generateVoxelWater || minY >= SeaLevel)
                return NodeOccupancy.Empty;
            return NodeOccupancy.Mixed;
        }

        bool fullySolid = minHeight > maxY + surfaceEpsilon;
        // The surface must actually enter the cell: a cell whose terrain surface sits at its bottom
        // boundary is open air and must subdivide (or be empty), not become a degenerate solid sliver.
        bool surfaceCell = !fullySolid
            && minHeight >= minY - surfaceEpsilon
            && maxHeight > minY + surfaceEpsilon;

        if (!fullySolid && !surfaceCell)
            return NodeOccupancy.Mixed;

        if (surfaceCell && !IsSurfaceGeometryRepresentable(minX, minY, minZ, maxX, maxY, maxZ, cache))
            return NodeOccupancy.Mixed;

        int midX = minX + ((maxX - minX) / 2);
        int midZ = minZ + ((maxZ - minZ) / 2);
        var center = cache.GetCenterSample(midX, midZ);
        float slope = (maxX - minX) <= 1 ? cache.EstimateSlope(minX, minZ) : 0f;

        // Exposed cells resolve their payload at the surface band (the skin the cell represents),
        // not at the cell top: the terrain surface may lie above the top at the cell center while
        // dipping inside the cell elsewhere, which must not change the represented surface material.
        int specMaxY = surfaceCell ? (int)MathF.Floor(center.Height) : maxY;

        spec = ResolveLayeredVoxel(
            catalog,
            center.BiomeName,
            center.Height,
            midX,
            minY,
            specMaxY,
            midZ,
            slope,
            isExposedSurface: surfaceCell,
            cache.Seed);

        // Coarse cells must not swallow a material/resource band boundary or a footprint transition.
        if (!IsCellPayloadUniform(catalog, cache, minX, minY, minZ, maxX, maxY, maxZ, (minHeight, maxHeight), surfaceCell, spec))
            return NodeOccupancy.Mixed;

        // Resources are a layer of a cell. Only where the applicable content rule permits resources,
        // evaluate the rule over the candidate volume; the coarse payload is the uniform result of
        // that evaluation, never an arbitrary sample point.
        if (spec.OresEnabled && string.Equals(spec.BlockId, "stone", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryProbeUniformResource(cache, minX, minY, minZ, maxX, maxY, maxZ, surfaceCell, out var resource))
                return NodeOccupancy.Mixed;
            spec = spec with { ResourceId = resource };
        }
        else if (spec.ResourceId is not null)
        {
            spec = spec with { ResourceId = null };
        }

        if (surfaceCell && generateVoxelWater && minY < SeaLevel)
        {
            int submerged = CountSubmergedTopCorners(minX, minY, minZ, maxX, maxY, maxZ, cache);
            if (submerged == 4)
                submergedFluidId = "water";
            else if (submerged != 0)
                return NodeOccupancy.Mixed; // shoreline: keep fine so the water cap stays local
        }

        return surfaceCell ? NodeOccupancy.Surface : NodeOccupancy.Solid;
    }

    /// <summary>
    /// Maximum deviation between the heightfield and a cell's bilinear top. This is deliberately at
    /// float-noise level: a coarse cell must reproduce the fine representation's surface exactly.
    /// A looser tolerance would move terrain vertices and silently trade geometry for node counts.
    /// </summary>
    private const float SurfaceFitTolerance = 1e-3f;

    /// <summary>Depth band boundaries of <see cref="ResolveLayeredVoxel"/>; must stay in sync with it.</summary>
    private const float SurfaceBandDepth = 0.8f;
    private const float StoneBandDepth = 3.0f;

    /// <summary>
    /// True when the terrain heightfield over the cell footprint is reproduced by the bilinear
    /// surface through the four displaced top corners within <see cref="SurfaceFitTolerance"/>.
    /// </summary>
    private static bool IsSurfaceGeometryRepresentable(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache)
    {
        int size = maxX - minX;
        float h00 = Math.Clamp(cache.GetCornerHeight(minX, minZ), minY, maxY);
        float h10 = Math.Clamp(cache.GetCornerHeight(maxX, minZ), minY, maxY);
        float h01 = Math.Clamp(cache.GetCornerHeight(minX, maxZ), minY, maxY);
        float h11 = Math.Clamp(cache.GetCornerHeight(maxX, maxZ), minY, maxY);

        for (int z = minZ; z < maxZ; z++)
        {
            float v = ((z + 0.5f) - minZ) / size;
            for (int x = minX; x < maxX; x++)
            {
                float u = ((x + 0.5f) - minX) / size;
                float predicted = Bilinear(h00, h10, h01, h11, u, v);
                float actual = Math.Clamp(cache.GetCenterHeight(x, z), minY, maxY);
                if (MathF.Abs(actual - predicted) > SurfaceFitTolerance)
                    return false;
            }
        }

        return true;
    }

    private static float Bilinear(float h00, float h10, float h01, float h11, float u, float v)
    {
        float a = h00 + ((h10 - h00) * u);
        float b = h01 + ((h11 - h01) * u);
        return a + ((b - a) * v);
    }

    /// <summary>
    /// True when a coarse cell can carry one body block (and, for a surface cell, one cover) without
    /// crossing a strata/surface band boundary, a footprint material transition, or a resource-bearing
    /// cell. The ore rule is probed at its own resolution (2x2x2 cluster hash + per-unit fine hash);
    /// probing decides whether fine storage is required and allocates no octree nodes.
    /// </summary>
    private static bool IsCellPayloadUniform(
        IReadOnlyDictionary<string, BiomeAssetDefinition> catalog,
        ColumnSampleCache cache,
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        (float Min, float Max) heightRange,
        bool exposed,
        in LayeredVoxelSpec spec)
    {
        float minHeight = heightRange.Min;
        float maxHeight = heightRange.Max;

        if (exposed)
        {
            // A surface cell may span the surface band but must not swallow the stone band.
            if (minHeight - minY >= StoneBandDepth)
                return false;
        }
        else
        {
            // Sub-surface cells must lie entirely within one material band.
            bool entirelyStone = minHeight - maxY >= StoneBandDepth;
            bool entirelyDirt = maxHeight - minY < StoneBandDepth && minHeight - maxY >= SurfaceBandDepth;
            if (!entirelyStone && !entirelyDirt)
                return false;
        }

        for (int i = 0; i < 4; i++)
        {
            int cx = (i & 1) == 0 ? minX : maxX;
            int cz = (i & 2) == 0 ? minZ : maxZ;
            var sample = cache.GetCenterSample(cx, cz);
            float slope = cache.EstimateSlope(cx, cz);

            LayeredVoxelSpec corner = exposed
                ? ResolveLayeredVoxel(catalog, sample.BiomeName, sample.Height, cx, minY, (int)MathF.Floor(sample.Height), cz, slope, isExposedSurface: true, cache.Seed)
                : ResolveLayeredVoxel(catalog, sample.BiomeName, sample.Height, cx, minY, maxY, cz, slope, isExposedSurface: false, cache.Seed);

            if (!SameBodyMaterial(spec, corner))
                return false;
            if (exposed && !string.Equals(spec.CoverId, corner.CoverId, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Evaluates the established ore rule over a candidate cell volume and returns whether every
    /// unit cell resolves the same resource. This is a rule probe, not a representation: it allocates
    /// no octree nodes. The rule's 2x2x2 cluster roll gates per-unit fine hashes so clusters that
    /// cannot carry resources are skipped.
    /// </summary>
    private static bool TryProbeUniformResource(
        ColumnSampleCache cache,
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        bool surfaceCell,
        out string? resource)
    {
        resource = null;
        bool hasValue = false;
        int seed = cache.Seed;

        for (int gz = minZ >> 1; gz <= (maxZ - 1) >> 1; gz++)
        {
            int z0 = Math.Max(minZ, gz << 1);
            int z1 = Math.Min(maxZ, (gz << 1) + 2);
            for (int gy = minY >> 1; gy <= (maxY - 1) >> 1; gy++)
            {
                int y0 = Math.Max(minY, gy << 1);
                int y1 = Math.Min(maxY, (gy << 1) + 2);
                for (int gx = minX >> 1; gx <= (maxX - 1) >> 1; gx++)
                {
                    int x0 = Math.Max(minX, gx << 1);
                    int x1 = Math.Min(maxX, (gx << 1) + 2);

                    if (surfaceCell)
                    {
                        var range = cache.SampleHeightRange(x0, z0, x1, z1);
                        if (y0 >= range.MaxHeight)
                            continue; // this cluster is entirely above the represented surface
                    }

                    bool clusterFree = OreClusterRoll(gx, gy, gz, seed) <= LowestOreClusterThreshold;
                    bool clusterHadSolid = false;
                    bool clusterHadOre = false;

                    for (int y = y0; y < y1; y++)
                    {
                        for (int z = z0; z < z1; z++)
                        {
                            for (int x = x0; x < x1; x++)
                            {
                                if (surfaceCell && y >= cache.GetCenterHeight(x, z))
                                    continue; // air above the represented solid body

                                clusterHadSolid = true;
                                if (clusterFree)
                                    continue;

                                string? ore = cache.GetOreResource(x, y, z, seed);
                                if (ore is null)
                                    continue;
                                clusterHadOre = true;

                                if (!hasValue)
                                {
                                    resource = ore;
                                    hasValue = true;
                                }
                                else if (!string.Equals(ore, resource, StringComparison.OrdinalIgnoreCase))
                                {
                                    return false;
                                }
                            }
                        }
                    }

                    if (!clusterHadSolid)
                        continue;

                    // Every solid cluster contributes its resource result to the candidate.
                    // A cluster with no ore contributes null and must agree with all other
                    // represented solid units.
                    if (!clusterHadOre)
                    {
                        if (!hasValue)
                        {
                            resource = null;
                            hasValue = true;
                        }
                        else if (resource is not null)
                        {
                            return false;
                        }
                    }
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Generation-side body comparison for footprint/band consistency. Resource uniformity over the
    /// cell volume is established exactly by <see cref="TryProbeUniformResource"/>.
    /// </summary>
    private static bool SameBodyMaterial(in LayeredVoxelSpec a, in LayeredVoxelSpec b)
        => string.Equals(a.BlockId, b.BlockId, StringComparison.OrdinalIgnoreCase);

    private static int CountSubmergedTopCorners(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache)
    {
        float threshold = WaterSurfaceY - 0.005f;
        int count = 0;
        if (Math.Clamp(cache.GetCornerHeight(minX, minZ), minY, maxY) < threshold) count++;
        if (Math.Clamp(cache.GetCornerHeight(maxX, minZ), minY, maxY) < threshold) count++;
        if (Math.Clamp(cache.GetCornerHeight(minX, maxZ), minY, maxY) < threshold) count++;
        if (Math.Clamp(cache.GetCornerHeight(maxX, maxZ), minY, maxY) < threshold) count++;
        return count;
    }

    private static string? ResolvePostCaveFluid(bool baseSolid, int minY, float centerHeight, in CaveSample cave)
    {
        if (!baseSolid)
            return minY < SeaLevel ? "water" : null;

        if (!cave.IsCarved)
            return null;

        if (cave.FluidId is not null)
            return cave.FluidId;

        if (cave.IsSurfaceOpening && minY < SeaLevel && centerHeight < SeaLevel)
            return "water";

        return null;
    }

    private static GeneratedNodeResult BuildWaterLeafNode()
        => BuildFluidLeafNode("water");

    private static GeneratedNodeResult BuildFluidLeafNode(string fluidId)
    {
        var fluid = new EditableOctreeNode(OctreeCellState.Solid);
        fluid.SetLayeredState(fluidId, null, null, null, fluidLevel: 0);
        for (int f = 0; f < 6; f++)
            fluid.SetStoredFaceMaterial((OctreeFace)f, fluidId);
        return new GeneratedNodeResult(fluid, 2);
    }

    private static bool HasSubmergedTopCorner(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache)
        => CountSubmergedTopCorners(minX, minY, minZ, maxX, maxY, maxZ, cache) > 0;

    private static GeneratedNodeResult BuildSolidLeafNode(
        int minX,
        int minY,
        int minZ,
        int maxX,
        int maxY,
        int maxZ,
        ColumnSampleCache cache,
        in LayeredVoxelSpec spec,
        bool includeSurfaceShaping,
        string? submergedFluidId = null)
    {
        var solid = new EditableOctreeNode(OctreeCellState.Solid);
        int count = 1;

        solid.SetLayeredState(spec.BlockId, spec.ResourceId, spec.CoverId, submergedFluidId: submergedFluidId);
        count++;

        for (int f = 0; f < 6; f++)
        {
            solid.SetStoredFaceMaterial((OctreeFace)f, spec.LegacyMaterial);
            count++;
        }

        if (includeSurfaceShaping)
            count += ApplyTopCornerDisplacementsDirect(solid, minX, minY, minZ, maxX, maxY, maxZ, cache);

        return new GeneratedNodeResult(solid, count);
    }

    private readonly record struct GeneratedNodeResult(
        EditableOctreeNode Node,
        int CommandEquivalentCount);
}
