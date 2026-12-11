namespace LunarRay.Core.Mesher;

/// <summary>
/// Gate for the mesh/render-pipeline instrumentation. Instrumentation is kept permanently in the
/// tree because it is the only way to attribute per-chunk cost, but it must never cost anything in
/// a normal run.
///
/// <para>
/// Two layers:
/// <list type="bullet">
/// <item><b>Compile time.</b> Only builds with <c>LUNARRAY_DIAGNOSTICS</c> defined contain the
/// measurement code. <c>Directory.Build.props</c> defines it for Debug and for Release when
/// <c>-p:LunarRayDiagnostics=true</c> is passed, so a shipping build has no counters, no timers and
/// no branches at all. When it is not defined <see cref="Enabled"/> is a <c>const false</c>, which
/// the compiler folds away.</item>
/// <item><b>Run time.</b> Even in a diagnostics build nothing is collected unless
/// <c>LUNARRAY_MESH_DIAG=1</c> is set, so the normal game path allocates no metric objects.</item>
/// </list>
/// </para>
/// </summary>
internal static class MeshDiagnostics
{
#if LUNARRAY_DIAGNOSTICS
    internal const bool CompiledIn = true;
    internal static readonly bool Enabled =
        Environment.GetEnvironmentVariable("LUNARRAY_MESH_DIAG") == "1";
#else
    internal const bool CompiledIn = false;
    internal const bool Enabled = false;
#endif
}
