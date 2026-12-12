namespace LunarRay.Core.Mesher;

/// <summary>A shared deadline for all persistent reads in one worker job.</summary>
public sealed class QuantizedSurfaceReadBudget
{
    private readonly long _deadline;
    public QuantizedSurfaceReadBudget(TimeSpan duration)
    {
        if (duration < TimeSpan.Zero || duration > TimeSpan.FromSeconds(1))
            throw new ArgumentOutOfRangeException(nameof(duration));
        _deadline = System.Diagnostics.Stopwatch.GetTimestamp() +
            (long)(duration.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
    }
    internal TimeSpan Remaining
    {
        get
        {
            long ticks = _deadline - System.Diagnostics.Stopwatch.GetTimestamp();
            return ticks <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds((double)ticks / System.Diagnostics.Stopwatch.Frequency);
        }
    }
}

/// <summary>
/// Optional async-safe bounded store abstraction for persisted quantized surface products.
/// </summary>
public interface IQuantizedSurfaceProductStore
{
    bool TryGet(byte[] key, out Task<byte[]?> result);
    bool TryPut(byte[] key, byte[] value, out Task<bool> result);
}
