namespace LunarRay.Core.Renderer;

/// <summary>Owns all resources for one successful upload.</summary>
internal sealed class SurfaceUpload<T> : IDisposable where T : IDisposable
{
    private readonly List<T> _batches;
    private bool _disposed;
    internal IReadOnlyList<T> Batches => _batches;

    private SurfaceUpload(int count) => _batches = new List<T>(count);

    internal static SurfaceUpload<T> Create(IReadOnlyList<SurfaceDrawBatch> batches, Func<SurfaceDrawBatch, T> upload)
    {
        var result = new SurfaceUpload<T>(batches.Count);
        try
        {
            foreach (var batch in batches)
                result._batches.Add(upload(batch));
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        for (int i = _batches.Count - 1; i >= 0; i--)
            _batches[i].Dispose();
        _batches.Clear();
    }
}
