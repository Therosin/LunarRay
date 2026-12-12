using System.Diagnostics;
using System.Numerics;
using LunarRay.Assets;
using LunarRay.Core.Materials;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using LunarRay.Core.World.Content;
using LunarRay.FileSystem;

// ---------------------------------------------------------------------------------------------------
// Octree quantization benchmark. NOT renderer integration: it generates real terrain chunks, derives
// quantized snapshots at several levels, and measures both quantization and the downstream mesher.
// Run:  dotnet run --project tools/QuantBench -c Release -- [--grid N] [--depth D] [--levels L] [--spacing S]
// ---------------------------------------------------------------------------------------------------

var directory = new DirectoryInfo(AppContext.BaseDirectory);
while (directory is not null)
{
    var assets = Path.Combine(directory.FullName, "package", "Assets");
    if (Directory.Exists(assets))
    {
        LuaFSBinder.MountVFS(new VirtualFileSystem("assets", assets));
        break;
    }
    directory = directory.Parent;
}
if (directory is null)
{
    Console.Error.WriteLine("Could not locate package/Assets. Run from the repository.");
    return 2;
}

int Arg(string name, int fallback)
{
    int index = Array.IndexOf(args, name);
    if (index < 0 || index + 1 >= args.Length || !int.TryParse(args[index + 1], out int value))
        return fallback;
    return value;
}

double ArgDouble(string name, double fallback)
{
    int index = Array.IndexOf(args, name);
    if (index < 0 || index + 1 >= args.Length
        || !double.TryParse(args[index + 1], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value))
        return fallback;
    return value;
}

int grid = Math.Clamp(Arg("--grid", 4), 1, 12);
int depth = Math.Clamp(Arg("--depth", 4), 3, 6);
int maxLevel = Math.Clamp(Arg("--levels", 4), 1, 6);
int spacingChunks = Math.Clamp(Arg("--spacing", 4), 1, 64);
int seed = Arg("--seed", 1337);
double relativeCap = Math.Clamp(ArgDouble("--cap", 0.1), 0.001, 0.5);
var options = new OctreeQuantizationOptions { RelativeErrorCap = relativeCap };

var registry = WorldContentRegistry.LoadFromAssetsVfs();
var catalog = BiomeAssetCatalog.LoadFromAssetsVfs();
var templates = TemplateAssetCatalog.LoadFromAssetsVfs();
var stamps = StampAssetCatalog.LoadFromAssetsVfs();
OctreeBiomeTerrainGenerator.ConfigureWorldScale(256, 85f);
var provider = new OrganicBiomeProvider(
    catalog.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray(), cellSize: 256f, seed: seed);

var streamer = new OctreeChunkStreamer
{
    CellSize = 1f,
    BiomeProvider = provider,
    ContentRegistry = registry,
    SmoothTerrainNormals = true,
    FoliageEnabled = false,
    ShowWater = true,
    EnableFluidSimulation = false,
};
streamer.ConfigureStreamingWorld(catalog, templates, seed, depth, stamps);
float chunk = streamer.ChunkWorldSize;
var content = new RegistrySurfaceContent(registry);

var cases = new List<Case>();
int seedChunkX = 2;
int seedChunkZ = 2;
for (int gx = 0; gx < grid; gx++)
{
    for (int gz = 0; gz < grid; gz++)
    {
        int ox = (seedChunkX + (gx * spacingChunks)) * (int)chunk;
        int oz = (seedChunkZ + (gz * spacingChunks)) * (int)chunk;
        float height = streamer.SampleTerrainHeightAt(ox + (chunk * 0.5f), oz + (chunk * 0.5f));
        // Centre the chunk vertically on the surface so it contains both air and terrain.
        int oy = (int)MathF.Floor((height - (chunk * 0.5f)) / chunk) * (int)chunk;
        oy = Math.Clamp(oy, 0, (int)(256f - chunk));

        var settings = new OctreeBiomeGenerationSettings
        {
            Seed = seed,
            TargetDepth = depth,
            OriginX = ox,
            OriginY = oy,
            OriginZ = oz,
            TerrainQuantizationLevel = 0,
        };
        var world = new EditableOctreeWorld(OctreeCellState.Empty);
        var generation = OctreeBiomeTerrainGenerator.GenerateIntoWorld(
            world, provider, catalog, settings,
            includeCommands: false, preloadedTemplates: templates,
            generateVoxelWater: true, preloadedStamps: stamps);
        var root = world.Root;
        var origin = new Vector3(ox, oy, oz);
        string name = $"real[{gx},{gz}]";
        string biome = provider.GetBiomeAt(ox + (chunk * 0.5f), oz + (chunk * 0.5f));
        cases.Add(new Case(name, $"real h={height:F1} hash={generation.StateHash[..6]}", root, origin, chunk, biome));
    }
}

// Supplemental cases the generator may not stress in every world seed.
cases.Add(new Case("synthetic-slope", "synthetic", BuildSlope(16f), Vector3.Zero, 16f, "synthetic"));
cases.Add(new Case("synthetic-hill", "synthetic", BuildHeightfield(16f, 4), Vector3.Zero, 16f, "synthetic"));
cases.Add(new Case("synthetic-tunnel", "synthetic", BuildTunnel(16f), Vector3.Zero, 16f, "synthetic"));

// An "edited" chunk: clone a real chunk, refine one leaf and add a local spike.
if (cases.Count > 0)
{
    var source = cases[0].Root.CloneDeep();
    var leaf = FirstSubdividableLeaf(source);
    if (leaf is not null)
    {
        leaf.Subdivide();
        for (byte i = 0; i < 8; i++)
            leaf.GetChildOrThrow(i).Subdivide();
        var detail = leaf.GetChildOrThrow(7).GetChildOrThrow(5);
        detail.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0, 0.4f, 0));
        cases.Add(new Case("synthetic-edited", "synthetic", source, cases[0].Origin, cases[0].Size, cases[0].Biome));
    }
}

Console.WriteLine($"grid={grid} depth={depth} chunk={chunk} spacingChunks={spacingChunks} levels=1..{maxLevel}");

var aggregates = new Dictionary<int, List<LevelRow>>();
foreach (var testCase in cases)
{
    var bio = Classify(testCase.Root, testCase.Origin, testCase.Size);
    Console.WriteLine();
    Console.WriteLine($"[{testCase.Name}] {testCase.Category} origin={testCase.Origin} " +
        $"nodes={bio.Nodes} leaves={bio.Leaves} solid={bio.SolidLeaves} empty={bio.EmptyLeaves} " +
        $"height=[{bio.MinSolidY:F1},{bio.MaxSolidY:F1}] caveColumns={bio.CaveColumns} materials={bio.Materials}");

    double sourceMeshMs = 0;
    int sourceTriangles = 0;
    try
    {
        MeasureMesh(testCase, out sourceMeshMs, out sourceTriangles);
        Console.WriteLine($"  source mesh={sourceMeshMs:F2}ms tris={sourceTriangles}");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  source mesh FAILED: {ex.GetType().Name}: {ex.Message}");
    }

    for (int level = 1; level <= maxLevel; level++)
    {
        QuantizedOctree quantized;
        double quantMs;
        long alloc;
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            quantized = OctreeQuantizer.Quantize(testCase.Root, new QuantizationBounds(testCase.Origin, testCase.Size),
                level, options, new RegistryQuantContent(registry));
            quantMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            alloc = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  L{level} QUANTIZE FAILED: {ex.GetType().Name}: {ex.Message}");
            continue;
        }

        double meshMs = 0;
        int triangles = 0;
        bool meshed = true;
        try
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long start = Stopwatch.GetTimestamp();
            var mesh = AdaptiveSurfaceMesher.Build(
                new SurfaceOctree(quantized.Root, new MeshRegion(testCase.Origin, testCase.Size), content), content);
            meshMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            triangles = mesh.Stats.Triangles;
        }
        catch (Exception ex)
        {
            meshed = false;
            Console.WriteLine($"  L{level} MESH FAILED: {ex.GetType().Name}: {ex.Message}");
        }

        var stats = quantized.Stats;
        // The fully-refined synthetic slope stores surface detail above/below child cells, so a
        // cell-descent sampler cannot resolve its union. Its correctness is covered by unit tests;
        // exclude it from the independent deviation aggregate.
        var deviation = testCase.Name == "synthetic-slope"
            ? new Deviation(0, 0, 0, 0, 0, 0)
            : MeasureDeviation(testCase.Root, quantized.Root, testCase.Origin, testCase.Size, stats.Tolerance);
        string rejections = string.Join(",", stats.Rejections
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .Select(kv => $"{kv.Key}:{kv.Value}"));
        Console.WriteLine($"  L{level} quant={quantMs:F2}ms alloc={alloc / (1024.0 * 1024.0):F2}MB " +
            $"leaves={stats.ResultLeaves}/{stats.SourceLeaves} accepted={stats.CandidatesAccepted}/{stats.CandidateAttempts} " +
            $"errMax={stats.MaxError:F4} devMax={deviation.Max:F4} devMean={deviation.Mean:F4} " +
            $"topoChange={deviation.MismatchedColumns}/{deviation.Columns} withinTol={deviation.WithinToleranceColumns}/{deviation.Columns} tol={stats.Tolerance:F4} " +
            $"mesh={meshMs:F2}ms tris={triangles} rej=[{rejections}]");

        if (!aggregates.TryGetValue(level, out var rows))
            aggregates[level] = rows = [];
        rows.Add(new LevelRow(testCase.Biome, quantMs, alloc, stats, meshMs, triangles, sourceTriangles, meshed, deviation));
    }
}

Console.WriteLine();
Console.WriteLine("=== aggregate (per level) ===");
Console.WriteLine("level  chunks  qMs(avg)  allocMB(avg)  leaves%   tris%    meshMs(avg)  combinedMs  errMax(avg)  devMax  devMean  topoChange%  withinTol%  accept%");
foreach (var level in aggregates.Keys.OrderBy(k => k))
{
    var rows = aggregates[level];
    if (rows.Count == 0)
        continue;
    double q = rows.Average(r => r.QuantMs);
    double alloc = rows.Average(r => r.Alloc / (1024.0 * 1024.0));
    double leafPct = 100.0 * rows.Sum(r => r.Stats.ResultLeaves) / Math.Max(1, rows.Sum(r => r.Stats.SourceLeaves));
    double triPct = 100.0 * rows.Sum(r => r.Triangles) / Math.Max(1, rows.Sum(r => r.SourceTriangles));
    double meshMs = rows.Average(r => r.MeshMs);
    double err = rows.Average(r => r.Stats.MaxError);
    var devRows = rows.Where(r => r.Deviation.Columns > 0).ToList();
    double devMax = devRows.Count == 0 ? 0 : devRows.Max(r => r.Deviation.Max);
    double devMean = devRows.Count == 0 ? 0 : devRows.Average(r => r.Deviation.Mean);
    double topoChange = 100.0 * devRows.Sum(r => r.Deviation.MismatchedColumns) / Math.Max(1, devRows.Sum(r => r.Deviation.Columns));
    double within = 100.0 * devRows.Sum(r => r.Deviation.WithinToleranceColumns) / Math.Max(1, devRows.Sum(r => r.Deviation.Columns));
    double accept = 100.0 * rows.Sum(r => r.Stats.CandidatesAccepted) / Math.Max(1, rows.Sum(r => r.Stats.CandidateAttempts));
    Console.WriteLine($"{level,5}  {rows.Count,6}  {q,8:F2}  {alloc,12:F2}  {leafPct,7:F1}%  {triPct,6:F1}%  " +
        $"{meshMs,11:F2}  {q + meshMs,10:F2}  {err,11:F4}  {devMax,6:F3}  {devMean,7:F3}  {topoChange,10:F1}%  {within,8:F1}%  {accept,7:F1}%");
}

Console.WriteLine();
Console.WriteLine("=== aggregate (per biome) ===");
Console.WriteLine("biome            level  chunks  leaves%   tris%    devMax  devMean  topoChange%  withinTol%");
foreach (var biome in cases.Select(c => c.Biome).Distinct().OrderBy(b => b, StringComparer.Ordinal))
{
    foreach (var level in aggregates.Keys.OrderBy(k => k))
    {
        var rows = aggregates[level].Where(r => r.Biome == biome).ToList();
        if (rows.Count == 0)
            continue;
        double leafPct = 100.0 * rows.Sum(r => r.Stats.ResultLeaves) / Math.Max(1, rows.Sum(r => r.Stats.SourceLeaves));
        double triPct = 100.0 * rows.Sum(r => r.Triangles) / Math.Max(1, rows.Sum(r => r.SourceTriangles));
        var devRows = rows.Where(r => r.Deviation.Columns > 0).ToList();
        double devMax = devRows.Count == 0 ? 0 : devRows.Max(r => r.Deviation.Max);
        double devMean = devRows.Count == 0 ? 0 : devRows.Average(r => r.Deviation.Mean);
        double topoChange = 100.0 * devRows.Sum(r => r.Deviation.MismatchedColumns) / Math.Max(1, devRows.Sum(r => r.Deviation.Columns));
    double within = 100.0 * devRows.Sum(r => r.Deviation.WithinToleranceColumns) / Math.Max(1, devRows.Sum(r => r.Deviation.Columns));
        Console.WriteLine($"{biome,-16} {level,5}  {rows.Count,6}  {leafPct,7:F1}%  {triPct,6:F1}%  {devMax,6:F3}  {devMean,7:F3}  {topoChange,10:F1}%  {within,8:F1}%");
    }
}

Console.WriteLine();
Console.WriteLine("=== leaf size distribution (chunk 0, level 2) ===");
if (cases.Count > 0)
{
    var sample = OctreeQuantizer.Quantize(cases[0].Root, new QuantizationBounds(cases[0].Origin, cases[0].Size), 2,
        options, new RegistryQuantContent(registry));
    Console.WriteLine("source: " + FormatSizes(sample.Stats.SourceLeafSizes));
    Console.WriteLine("result: " + FormatSizes(sample.Stats.ResultLeafSizes));
}

return 0;

// ---------------------------------------------------------------------------------------------------

static string FormatSizes(IReadOnlyDictionary<float, int> sizes) =>
    string.Join("  ", sizes.OrderBy(kv => -kv.Key).Select(kv => $"{kv.Key:0.###}m:{kv.Value}"));

void MeasureMesh(Case testCase, out double elapsedMs, out int triangles)
{
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    long start = Stopwatch.GetTimestamp();
    var mesh = AdaptiveSurfaceMesher.Build(
        new SurfaceOctree(testCase.Root, new MeshRegion(testCase.Origin, testCase.Size), content), content);
    elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    triangles = mesh.Stats.Triangles;
}

/// <summary>
/// Independent surface check: samples columns and compares every solid/empty transition (top to
/// bottom) between source and quantized trees. This is not a two-sided mesh Hausdorff, but it
/// catches filled/erased cavities and height drift without trusting the quantizer's own error.
/// </summary>
static Deviation MeasureDeviation(EditableOctreeNode source, EditableOctreeNode quantized, Vector3 origin, float size,
    double tolerance)
{
    const int lateral = 10;
    const int steps = 128;
    float xzStep = size / lateral;
    float yStep = size / steps;
    var a = new float[steps];
    var b = new float[steps];
    double sum = 0;
    double max = 0;
    int pairs = 0;
    int mismatched = 0;
    int withinTolerance = 0;
    int columns = 0;
    for (int ix = 0; ix < lateral; ix++)
    {
        for (int iz = 0; iz < lateral; iz++)
        {
            columns++;
            float x = origin.X + ((ix + 0.5f) * xzStep);
            float z = origin.Z + ((iz + 0.5f) * xzStep);
            int na = ColumnSurfaces(source, origin, size, x, z, yStep, steps, a);
            int nb = ColumnSurfaces(quantized, origin, size, x, z, yStep, steps, b);
            if (na != nb)
            {
                // A changed number of solid intervals is a topology change, not a distance error.
                // Report it separately and never count it as a successful approximation.
                mismatched++;
                continue;
            }
            bool within = true;
            for (int i = 0; i < na; i++)
            {
                double d = Math.Abs(a[i] - b[i]);
                sum += d;
                if (d > max) max = d;
                if (d > tolerance) within = false;
                pairs++;
            }
            if (within) withinTolerance++;
        }
    }
    return new Deviation(max, pairs == 0 ? 0 : sum / pairs, mismatched, withinTolerance, columns, pairs);
}

static int ColumnSurfaces(EditableOctreeNode root, Vector3 origin, float size, float x, float z,
    float yStep, int steps, float[] buffer)
{
    int count = 0;
    bool previous = false;
    for (int k = 0; k < steps; k++)
    {
        float y = origin.Y + size - ((k + 0.5f) * yStep);
        bool current = IsSolidAt(root, origin, size, new Vector3(x, y, z));
        if (current != previous)
        {
            buffer[count++] = y;
            previous = current;
        }
    }
    return count;
}

static Bio Classify(EditableOctreeNode root, Vector3 origin, float size)
{
    int nodes = 0, leaves = 0, solid = 0, empty = 0;
    float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
    var materials = new HashSet<string>(StringComparer.Ordinal);
    var stack = new Stack<(EditableOctreeNode Node, Vector3 Min, float Size)>();
    stack.Push((root, origin, size));
    while (stack.Count > 0)
    {
        var (node, min, nodeSize) = stack.Pop();
        nodes++;
        if (!node.IsInternal)
        {
            leaves++;
            if (node.LeafState == OctreeCellState.Solid)
            {
                solid++;
                if (node.BlockId is not null)
                    materials.Add(node.BlockId);
                for (int c = 0; c < 8; c++)
                {
                    var p = OctreeCellGeometry.Corner(node, min, nodeSize, (OctreeCorner)c);
                    if (p.Y < minY) minY = p.Y;
                    if (p.Y > maxY) maxY = p.Y;
                }
            }
            else
            {
                empty++;
            }
            continue;
        }
        float half = nodeSize * 0.5f;
        for (byte i = 0; i < 8; i++)
        {
            var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
            stack.Push((node.GetChildOrThrow(i), min + offset, half));
        }
    }

    // Count columns with more than one solid interval (overhangs / cave ceilings).
    int caveColumns = 0;
    const int lateralSamples = 8;
    float step = size / lateralSamples;
    for (int x = 0; x < lateralSamples; x++)
    {
        for (int z = 0; z < lateralSamples; z++)
        {
            float wx = origin.X + ((x + 0.5f) * step);
            float wz = origin.Z + ((z + 0.5f) * step);
            int runs = 0;
            bool previous = false;
            for (float wy = origin.Y + (step * 0.5f); wy < origin.Y + size; wy += step)
            {
                bool current = IsSolidAt(root, origin, size, new Vector3(wx, wy, wz));
                if (current && !previous) runs++;
                previous = current;
            }
            if (runs > 1) caveColumns++;
        }
    }

    return new Bio(nodes, leaves, solid, empty,
        float.IsFinite(minY) ? minY : 0, float.IsFinite(maxY) ? maxY : 0, caveColumns, materials.Count);
}

static bool IsSolidAt(EditableOctreeNode root, Vector3 origin, float size, Vector3 point)
{
    var node = root;
    var min = origin;
    float cell = size;
    for (int d = 0; d < 64; d++)
    {
        if (!node.IsInternal)
            return PointInsideLeaf(node, min, cell, point);
        float half = cell * 0.5f;
        byte index = (byte)((point.X >= min.X + half ? 1 : 0)
            | (point.Y >= min.Y + half ? 2 : 0)
            | (point.Z >= min.Z + half ? 4 : 0));
        min += new Vector3(index & 1, (index >> 1) & 1, (index >> 2) & 1) * half;
        cell = half;
        node = node.GetChildOrThrow(index);
    }
    return false;
}

static bool PointInsideLeaf(EditableOctreeNode leaf, Vector3 min, float cell, Vector3 point)
{
    if (leaf.LeafState != OctreeCellState.Solid)
        return false;
    if (!leaf.HasAnyGeometryDeformation)
        return true;

    Span<Vector3> corners = stackalloc Vector3[8];
    for (int c = 0; c < 8; c++)
        corners[c] = OctreeCellGeometry.Corner(leaf, min, cell, (OctreeCorner)c);
    Span<float> lo = stackalloc float[4];
    Span<float> hi = stackalloc float[4];

    for (int axis = 0; axis < 3; axis++)
    {
        int l0 = axis == 0 ? 1 : 0;
        int l1 = axis == 2 ? 1 : 2;
        bool isHeightfield = true;
        for (int c = 0; c < 8 && isHeightfield; c++)
        {
            var unit = EditableOctreeWorld.CornerUnitOffset((OctreeCorner)c);
            float nominal0 = Component(min, l0) + (ComponentI(unit, l0) * cell);
            float nominal1 = Component(min, l1) + (ComponentI(unit, l1) * cell);
            if (MathF.Abs(Component(corners[c], l0) - nominal0) > cell * 1e-4f
                || MathF.Abs(Component(corners[c], l1) - nominal1) > cell * 1e-4f)
                isHeightfield = false;
        }
        if (!isHeightfield)
            continue;

        lo.Clear();
        hi.Clear();
        for (int c = 0; c < 8; c++)
        {
            var unit = EditableOctreeWorld.CornerUnitOffset((OctreeCorner)c);
            int idx = ComponentI(unit, l0) + (ComponentI(unit, l1) * 2);
            if (ComponentI(unit, axis) == 0)
                lo[idx] = Component(corners[c], axis);
            else
                hi[idx] = Component(corners[c], axis);
        }
        float u = Math.Clamp((Component(point, l0) - Component(min, l0)) / cell, 0f, 1f);
        float v = Math.Clamp((Component(point, l1) - Component(min, l1)) / cell, 0f, 1f);
        float lower = Bilinear(lo, u, v);
        float upper = Bilinear(hi, u, v);
        float along = Component(point, axis);
        return along >= MathF.Min(lower, upper) && along <= MathF.Max(lower, upper);
    }

    float minY = float.PositiveInfinity;
    float maxY = float.NegativeInfinity;
    for (int c = 0; c < 8; c++)
    {
        if (corners[c].Y < minY) minY = corners[c].Y;
        if (corners[c].Y > maxY) maxY = corners[c].Y;
    }
    return point.Y >= minY && point.Y <= maxY;
}

static float Component(Vector3 value, int axis) => axis == 0 ? value.X : axis == 1 ? value.Y : value.Z;
static int ComponentI((int X, int Y, int Z) value, int axis) => axis == 0 ? value.X : axis == 1 ? value.Y : value.Z;
static float Bilinear(ReadOnlySpan<float> c, float u, float v) =>
    (c[0] * (1 - u) * (1 - v)) + (c[1] * u * (1 - v)) + (c[2] * (1 - u) * v) + (c[3] * u * v);

static EditableOctreeNode? FirstSubdividableLeaf(EditableOctreeNode root)
{
    var stack = new Stack<EditableOctreeNode>();
    stack.Push(root);
    while (stack.Count > 0)
    {
        var node = stack.Pop();
        if (!node.IsInternal)
        {
            if (node.LeafState == OctreeCellState.Solid)
                return node;
            continue;
        }
        for (byte i = 0; i < 8; i++)
            stack.Push(node.GetChildOrThrow(i));
    }
    return null;
}

static EditableOctreeNode Solid(string block)
{
    var node = new EditableOctreeNode(OctreeCellState.Solid);
    node.SetLayeredState(block);
    return node;
}

static void Refine(EditableOctreeNode node, int depth)
{
    if (depth == 0)
        return;
    node.Subdivide();
    for (byte i = 0; i < 8; i++)
        Refine(node.GetChildOrThrow(i), depth - 1);
}

static EditableOctreeNode BuildSlope(float rootSize)
{
    var root = Solid("stone");
    root.AddCornerDisplacement(OctreeCorner.TopRightFront, new Vector3(0, -0.25f, 0));
    root.AddCornerDisplacement(OctreeCorner.TopRightBack, new Vector3(0, -0.25f, 0));
    Refine(root, 4);
    return root;
}

static EditableOctreeNode BuildHeightfield(float rootSize, int depth)
{
    var root = Solid("stone");
    Refine(root, depth);
    ConfigureHeightfield(root, Vector3.Zero, rootSize, depth, rootSize);
    return root;
}

static void ConfigureHeightfield(EditableOctreeNode node, Vector3 min, float size, int remaining, float rootSize)
{
    if (remaining == 0)
    {
        float h = (0.55f * rootSize) + (0.12f * rootSize * MathF.Sin((min.X + (size * 0.5f)) * 0.55f)
            * MathF.Cos((min.Z + (size * 0.5f)) * 0.47f));
        float bottom = min.Y;
        float top = min.Y + size;
        if (top <= h)
            return;
        if (bottom >= h)
        {
            node.ForceLeafState(OctreeCellState.Empty);
            return;
        }
        float target = MathF.Max(bottom + (size * 0.05f), MathF.Min(top, h));
        float displacement = (target - top) / size;
        for (int c = 0; c < 8; c++)
        {
            var unit = EditableOctreeWorld.CornerUnitOffset((OctreeCorner)c);
            if (unit.Y == 0)
                continue;
            node.AddCornerDisplacement((OctreeCorner)c, new Vector3(0, displacement, 0));
        }
        return;
    }
    float half = size * 0.5f;
    for (byte i = 0; i < 8; i++)
    {
        var offset = new Vector3(i & 1, (i >> 1) & 1, (i >> 2) & 1) * half;
        ConfigureHeightfield(node.GetChildOrThrow(i), min + offset, half, remaining - 1, rootSize);
    }
}

static EditableOctreeNode BuildTunnel(float rootSize)
{
    var root = Solid("stone");
    root.Subdivide();
    for (byte i = 0; i < 8; i++)
    {
        var child = root.GetChildOrThrow(i);
        child.Subdivide();
        for (byte j = 0; j < 8; j++)
        {
            var grand = child.GetChildOrThrow(j);
            int yIndex = (((i >> 1) & 1) * 2) + ((j >> 1) & 1);
            if (yIndex is 1 or 2)
                grand.ForceLeafState(OctreeCellState.Empty);
            else
                grand.SetLayeredState("stone");
        }
    }
    return root;
}

internal readonly record struct Case(string Name, string Category, EditableOctreeNode Root, Vector3 Origin, float Size,
    string Biome);

internal sealed record LevelRow(string Biome, double QuantMs, long Alloc, OctreeQuantizationStats Stats, double MeshMs,
    int Triangles, int SourceTriangles, bool Meshed, Deviation Deviation);

internal readonly record struct Deviation(double Max, double Mean, int MismatchedColumns,
    int WithinToleranceColumns, int Columns, int Pairs);

internal sealed record Bio(int Nodes, int Leaves, int SolidLeaves, int EmptyLeaves,
    float MinSolidY, float MaxSolidY, int CaveColumns, int Materials);

internal sealed class RegistryQuantContent(WorldContentRegistry registry) : IQuantizationContent
{
    public bool IsFluid(string? blockId) => registry.TryGetBlock(blockId, out var block) && block.IsFluid;
    public string PersistentContentId => "registry-v1";
}
