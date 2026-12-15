using System.Diagnostics;

namespace LunarRay.Core.Mesher;

/// <summary>
/// Diagnostic-only accounting for one surface build. Purely observational: nothing here feeds
/// back into meshing decisions, and every field is left untouched when no instance is supplied.
/// Ticks are <see cref="Stopwatch"/> timestamps; callers convert them.
/// </summary>
public sealed class SurfaceMeshMetrics
{
    // Stage wall-clock (Stopwatch ticks), accumulated by the mesher.
    public long TraversalTicks;   // Visit() recursion + FaceCovered occupancy tests
    public long CandidateTicks;   // CollectCandidates(): occluder discovery
    public long MaterialTicks;    // Material(): content-registry appearance resolution
    public long OcclusionTicks;   // Occlude()/Clip()/ClipVolumes(): general CSG
    public long EmissionTicks;    // per-face tessellation + polygon emission
    public long SeamTicks;        // CollectSeamPoints() seam vertex discovery
    public long AssemblyTicks;    // SurfaceAssembly.Build(): grouping, merging, triangulation

    // Path counters: how much work reaches which strategy.
    public long Leaves;
    public long Branches;
    public long FacesConsidered;
    public long FacesCoveredCulled;      // removed by neighbour occupancy before any geometry
    public long FacesPlanar;             // emitted as a single polygon (1 segment)
    public long FacesTessellated;        // warped: subdivided into segments^2 polygons
    public long Polygons;
    public long Candidates;
    public long Clips;
    public long ConvexFastPath;          // assembly: single convex contour, no tessellator
    public long TessCalls;               // assembly: general tessellator invoked
    public long UnionCalls;              // assembly: coplanar fragments merged via tessellator
    public long BiomeSamples;
    public long SeamSnaps;               // assembly: seam-constrained triangles re-split

    // Render-batch conversion (SurfaceDrawBatches.Convert), measured separately so the largest
    // single cost is attributable rather than assumed.
    public long ConvertValidateTicks;
    public long ConvertBlendTicks;
    public long ConvertFeatherTicks;
    public long ConvertBiomeTicks;
    public long ConvertBuildTicks;
    public long ConvertSections;
    public long ConvertBatches;
    public long ConvertVertices;
    public long ConvertMaterialKeyCalls;
    public long ConvertBoundaryChecks;
    public long ConvertBiomeCandidates;
    public long ConvertAllocatedBytes;

    // Phase 2: extraction path selection and assembly sub-stages.
    public long CoverageFastPath;        // face culled by direct opaque-cell containment
    public long CoverageFallback;        // face needed the general clip solve
    public long AssemblyGroupTicks;      // fragment grouping into material/plane buckets
    public long AssemblyUnionTicks;       // coplanar merging (tessellator)
    public long AssemblyTriangulateTicks;
    public long AssemblySeamIndexTicks;
    // Occlusion attribution: which clip form consumed the operations.
    public long ClipsOpaqueBox;
    public long ClipsPieces;
    public long ClipsOwner;

    // Tessellation population: emitted faces per segment count, and warp error sum (x1000).
    public long Seg1;
    public long Seg2;
    public long Seg4;
    public long Seg8;
    public long WarpErrorMilli;

    public void Reset() => this.CopyFrom(new SurfaceMeshMetrics());

    public void CopyFrom(SurfaceMeshMetrics other)
    {
        TraversalTicks = other.TraversalTicks;
        CandidateTicks = other.CandidateTicks;
        MaterialTicks = other.MaterialTicks;
        OcclusionTicks = other.OcclusionTicks;
        EmissionTicks = other.EmissionTicks;
        SeamTicks = other.SeamTicks;
        AssemblyTicks = other.AssemblyTicks;
        Leaves = other.Leaves;
        Branches = other.Branches;
        FacesConsidered = other.FacesConsidered;
        FacesCoveredCulled = other.FacesCoveredCulled;
        FacesPlanar = other.FacesPlanar;
        FacesTessellated = other.FacesTessellated;
        Polygons = other.Polygons;
        Candidates = other.Candidates;
        Clips = other.Clips;
        ConvexFastPath = other.ConvexFastPath;
        TessCalls = other.TessCalls;
        UnionCalls = other.UnionCalls;
        BiomeSamples = other.BiomeSamples;
        SeamSnaps = other.SeamSnaps;
        ConvertValidateTicks = other.ConvertValidateTicks;
        ConvertBlendTicks = other.ConvertBlendTicks;
        ConvertFeatherTicks = other.ConvertFeatherTicks;
        ConvertBiomeTicks = other.ConvertBiomeTicks;
        ConvertBuildTicks = other.ConvertBuildTicks;
        ConvertSections = other.ConvertSections;
        ConvertBatches = other.ConvertBatches;
        ConvertVertices = other.ConvertVertices;
        ConvertMaterialKeyCalls = other.ConvertMaterialKeyCalls;
        ConvertBoundaryChecks = other.ConvertBoundaryChecks;
        ConvertBiomeCandidates = other.ConvertBiomeCandidates;
        ConvertAllocatedBytes = other.ConvertAllocatedBytes;
        CoverageFastPath = other.CoverageFastPath;
        CoverageFallback = other.CoverageFallback;
        AssemblyGroupTicks = other.AssemblyGroupTicks;
        AssemblyUnionTicks = other.AssemblyUnionTicks;
        AssemblyTriangulateTicks = other.AssemblyTriangulateTicks;
        AssemblySeamIndexTicks = other.AssemblySeamIndexTicks;
        ClipsOpaqueBox = other.ClipsOpaqueBox;
        ClipsPieces = other.ClipsPieces;
        ClipsOwner = other.ClipsOwner;
        Seg1 = other.Seg1;
        Seg2 = other.Seg2;
        Seg4 = other.Seg4;
        Seg8 = other.Seg8;
        WarpErrorMilli = other.WarpErrorMilli;
    }

    public void Add(SurfaceMeshMetrics other)
    {
        TraversalTicks += other.TraversalTicks;
        CandidateTicks += other.CandidateTicks;
        MaterialTicks += other.MaterialTicks;
        OcclusionTicks += other.OcclusionTicks;
        EmissionTicks += other.EmissionTicks;
        SeamTicks += other.SeamTicks;
        AssemblyTicks += other.AssemblyTicks;
        Leaves += other.Leaves;
        Branches += other.Branches;
        FacesConsidered += other.FacesConsidered;
        FacesCoveredCulled += other.FacesCoveredCulled;
        FacesPlanar += other.FacesPlanar;
        FacesTessellated += other.FacesTessellated;
        Polygons += other.Polygons;
        Candidates += other.Candidates;
        Clips += other.Clips;
        ConvexFastPath += other.ConvexFastPath;
        TessCalls += other.TessCalls;
        UnionCalls += other.UnionCalls;
        BiomeSamples += other.BiomeSamples;
        SeamSnaps += other.SeamSnaps;
        ConvertValidateTicks += other.ConvertValidateTicks;
        ConvertBlendTicks += other.ConvertBlendTicks;
        ConvertFeatherTicks += other.ConvertFeatherTicks;
        ConvertBiomeTicks += other.ConvertBiomeTicks;
        ConvertBuildTicks += other.ConvertBuildTicks;
        ConvertSections += other.ConvertSections;
        ConvertBatches += other.ConvertBatches;
        ConvertVertices += other.ConvertVertices;
        ConvertMaterialKeyCalls += other.ConvertMaterialKeyCalls;
        ConvertBoundaryChecks += other.ConvertBoundaryChecks;
        ConvertBiomeCandidates += other.ConvertBiomeCandidates;
        ConvertAllocatedBytes += other.ConvertAllocatedBytes;
        CoverageFastPath += other.CoverageFastPath;
        CoverageFallback += other.CoverageFallback;
        AssemblyGroupTicks += other.AssemblyGroupTicks;
        AssemblyUnionTicks += other.AssemblyUnionTicks;
        AssemblyTriangulateTicks += other.AssemblyTriangulateTicks;
        AssemblySeamIndexTicks += other.AssemblySeamIndexTicks;
        ClipsOpaqueBox += other.ClipsOpaqueBox;
        ClipsPieces += other.ClipsPieces;
        ClipsOwner += other.ClipsOwner;
        Seg1 += other.Seg1;
        Seg2 += other.Seg2;
        Seg4 += other.Seg4;
        Seg8 += other.Seg8;
        WarpErrorMilli += other.WarpErrorMilli;
    }
}
