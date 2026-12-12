using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace LunarRay.Persistence;

/// <summary>
/// Disposable disk-backed product store (LRPROD09 framing). Two independent bounded lanes share a
/// committed index: a single authoritative writer (compression, appends, durable commits,
/// compaction) and a read lane that only ever touches records published by a successful commit.
/// Readers use positional I/O on their own handle, so they never wait behind compression, queue
/// backlog or a durable write flush.
/// </summary>
public sealed class BinaryProductStore : IAsyncDisposable
{
    private const int HeaderSize = 160;
    private const int SlotSize = 48;
    private const int SlotOffset = 64;
    private const int FramingSize = 48;
    private const int RecordHeaderSize = FramingSize + 32;
    private const int KeyHashOffset = 16;
    private const int KeyHashSize = 32;
    private const int DigestSize = 32;
    private const long MaxQueuedBytes = 32L * 1024 * 1024;
    private const int MaxKeyLength = 1024;
    // Stored and decoded records are each limited to 16 MiB. Compression may
    // temporarily hold its input, a growing MemoryStream and a compressed copy;
    // reads can hold both encoded and decoded arrays. These limits are independent
    // of the disk budget. Queued submissions are separately capped at 32 MiB.
    private const int MaxValueLength = 16 * 1024 * 1024;
    // Bounded write batching. A batch is flushed and committed once, and individual
    // completions are released only after that commit is durable.
    private const int MaxBatchRecords = 32;
    private const int MaxBatchBytes = 16 * 1024 * 1024;
    // Reads must never be held hostage by initialization: after this bound they are treated as
    // misses until the index is published, so terrain streaming cannot stall on slow storage.
    private const int ReadInitializationWaitMs = 2000;

    private static readonly byte[] Magic = "LRPROD09"u8.ToArray();
    private static readonly byte[] LegacyMagic = "LRPROD03"u8.ToArray();
    private static readonly byte[] FifthMagic = "LRPROD05"u8.ToArray();
    private static readonly byte[] PreviousMagic = "LRPROD06"u8.ToArray();
    private static readonly byte[] SeventhMagic = "LRPROD07"u8.ToArray();
    private static readonly byte[] EighthMagic = "LRPROD08"u8.ToArray();
    private static readonly byte[] StagingMarker = "LR-STAGE-09-V001"u8.ToArray();
    private static readonly byte[] EighthStagingMarker = "LR-STAGE-08-V001"u8.ToArray();
    private static readonly byte[] SeventhStagingMarker = "LR-STAGE-07-V001"u8.ToArray();

    private readonly string path;
    private readonly byte[] stagingOwner;
    private readonly Channel<ReadJob> readQueue;
    private readonly Channel<WriteJob> writeQueue;
    private readonly Task initialization;
    private readonly Task readWorker;
    private readonly Task writeWorker;
    // Guards the committed index and the generation pointer. Compression, disk I/O,
    // flushes and compaction copies all run outside this lock.
    private readonly ReaderWriterLockSlim indexLock = new(LockRecursionPolicy.NoRecursion);

    private FileGeneration? generation;
    // Non-zero while a compaction/clear is replacing the file. Reads are turned into misses for
    // the duration instead of pinning the generation that is about to be replaced.
    private int replacing;
    // Mirror of the active writer stream. Kept only so diagnostics and tests can reach
    // the live file without knowing about generations; never used by the store itself.
    private FileStream? file;
    private Dictionary<string, IndexEntry> entries = new();
    private long end;
    private long sequence;
    private long commitSerial;
    private int commitSlot;
    private long diskBudgetBytes;
    private bool unusable;
    private bool disposed;

    private long accepted, rejected, hits, misses, writes, evictions, corruptions;
    private long readOperations, writeOperations, readBytes, writeBytes;
    private long readTicks, writeTicks;
    private long readWaitTicks, writeWaitTicks, writeCommitTicks, compactionTicks, initTicks;
    private long readQueueDepthPeak, writeQueueDepthPeak;
    private long writeBatchRecords, writeBatches;
    private int pendingOperations;
    private long pendingBytes;
    private int pendingReads;
    private long residentMetadataBytes;
    private long diskUsageBytes;
    // Per-product breakdown. Keys are prefixed with a lane tag at their call sites (T:/F:/Q:);
    // untagged keys count as "other". Diagnostic only.
    private readonly long[] laneHits = new long[4];
    private readonly long[] laneMisses = new long[4];
    private readonly long[] laneWrites = new long[4];
#if PERSISTENCE_TESTS
    internal Action<string>? FaultInjection { get; set; }
#endif

    private void InjectFault(string boundary)
    {
#if PERSISTENCE_TESTS
        FaultInjection?.Invoke(boundary);
#endif
    }

    public readonly record struct StoreMetrics(long Accepted, long Rejected, long Hits,
        long Misses, long Writes, long Evictions, long Corruptions,
        long ReadOperations, long WriteOperations, long ReadBytes, long WriteBytes,
        long ReadTicks, long WriteTicks,
        long ReadWaitTicks, long ReadQueuePeak, long ReadExecTicks,
        long WriteWaitTicks, long WriteQueuePeak, long WriteExecTicks, long WriteCommitTicks,
        long CompactionTicks, long InitTicks, long WriteBatchRecords, long WriteBatches,
        int PendingReads, long WritePendingBytes);

    public StoreMetrics Metrics => new(
        Interlocked.Read(ref accepted), Interlocked.Read(ref rejected),
        Interlocked.Read(ref hits), Interlocked.Read(ref misses),
        Interlocked.Read(ref writes), Interlocked.Read(ref evictions),
        Interlocked.Read(ref corruptions),
        Interlocked.Read(ref readOperations), Interlocked.Read(ref writeOperations),
        Interlocked.Read(ref readBytes), Interlocked.Read(ref writeBytes),
        Interlocked.Read(ref readTicks), Interlocked.Read(ref writeTicks),
        Interlocked.Read(ref readWaitTicks), Interlocked.Read(ref readQueueDepthPeak), Interlocked.Read(ref readTicks),
        Interlocked.Read(ref writeWaitTicks), Interlocked.Read(ref writeQueueDepthPeak), Interlocked.Read(ref writeTicks),
        Interlocked.Read(ref writeCommitTicks),
        Interlocked.Read(ref compactionTicks), Interlocked.Read(ref initTicks),
        Interlocked.Read(ref writeBatchRecords), Interlocked.Read(ref writeBatches),
        Volatile.Read(ref pendingReads), Interlocked.Read(ref pendingBytes));

    public long DiskBudgetBytes => Volatile.Read(ref diskBudgetBytes);
    public long DiskUsageBytes => Interlocked.Read(ref diskUsageBytes);
    public int PendingOperations => Volatile.Read(ref pendingOperations);
    public long PendingBytes => Interlocked.Read(ref pendingBytes);
    public int PendingReads => Volatile.Read(ref pendingReads);
    public long ResidentMetadataBytes => Interlocked.Read(ref residentMetadataBytes);
    /// <summary>Last worker-observed file length exceeds the configured budget. Call TrySetDiskBudget to attempt a safe shrink.</summary>
    public bool IsOverBudget => Interlocked.Read(ref diskUsageBytes) > DiskBudgetBytes;

    /// <summary>Completes once the store has attempted to open and index the file. Never throws.</summary>
    public Task Initialization => initialization;
    /// <summary>True when initialization finished and the store did not fail closed.</summary>
    public bool IsReady => initialization.IsCompletedSuccessfully && Volatile.Read(ref generation) != null && !unusable;

    public readonly record struct ProductCounters(long Hits, long Misses, long Writes);
    public ProductCounters TerrainProducts => LaneCounters(1);
    public ProductCounters FoliageProducts => LaneCounters(2);
    public ProductCounters QuantizedProducts => LaneCounters(3);
    public ProductCounters OtherProducts => LaneCounters(0);

    private ProductCounters LaneCounters(int lane) => new(
        Interlocked.Read(ref laneHits[lane]),
        Interlocked.Read(ref laneMisses[lane]),
        Interlocked.Read(ref laneWrites[lane]));

    private static int LaneOf(byte[] key) => key.Length >= 2 && key[1] == (byte)':'
        ? key[0] switch
        {
            (byte)'T' => 1,
            (byte)'F' => 2,
            (byte)'Q' => 3,
            _ => 0,
        }
        : 0;

    private sealed record IndexEntry(byte[] Key, long Offset, int KeyLength, int StoredLength,
        int ValueLength, int Flags, long Sequence);

    private sealed record EncodedValue(byte[] Bytes, int DecodedLength, int Flags);

    /// <summary>
    /// One open file revision. The writer owns <see cref="Writer"/>; readers only use
    /// <see cref="ReadHandle"/> with positional reads. A retired generation keeps its read handle
    /// alive until the last reader releases it, so no read can observe a disposed handle or an
    /// offset that belongs to a different revision.
    /// </summary>
    private sealed class FileGeneration : IDisposable
    {
        public readonly FileStream Writer;
        public readonly SafeFileHandle ReadHandle;
        private int refs;
        private int retired;
        private int disposed;

        public FileGeneration(FileStream writer)
        {
            Writer = writer;
            // Read handle must stay compatible with the writer's share mode and must allow
            // replacement moves, so a compaction rename never blocks on live readers.
            ReadHandle = File.OpenHandle(writer.Name,
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        public int Refs => Volatile.Read(ref refs);

        public void AddRef() => Interlocked.Increment(ref refs);

        public void Release()
        {
            if (Interlocked.Decrement(ref refs) == 0 && Volatile.Read(ref retired) != 0)
                DisposeReadHandle();
        }

        public void Retire()
        {
            Volatile.Write(ref retired, 1);
            if (Volatile.Read(ref refs) == 0)
                DisposeReadHandle();
        }

        private void DisposeReadHandle()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { ReadHandle.Dispose(); } catch { }
        }

        public void Dispose()
        {
            Retire();
            try { Writer.Dispose(); } catch { }
        }
    }

    private sealed class ReadJob
    {
        public required TaskCompletionSource<byte[]?> Completion;
        public required byte[] Key;
        public long EnqueuedTicks;
    }

    private abstract class WriteJob
    {
        public TaskCompletionSource<bool> Completion = null!;
        public long EnqueuedTicks;
    }

    private sealed class PutJob : WriteJob
    {
        public required byte[] Key;
        public required byte[] Value;
        public long ReservedBytes;
    }

    private sealed class ClearJob : WriteJob { }

    private sealed class SetBudgetJob : WriteJob
    {
        public required long NewBudget;
    }

    private sealed class CheckpointJob : WriteJob { }

    public BinaryProductStore(string path, long diskBudgetBytes, int queueCapacity = 32
#if PERSISTENCE_TESTS
        , Action<string>? faultInjection = null
#endif
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (diskBudgetBytes < HeaderSize + 2 * (RecordHeaderSize + 1 + 32)) throw new ArgumentOutOfRangeException(nameof(diskBudgetBytes));
        if (queueCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        this.path = Path.GetFullPath(path);
        string ownerPath = OperatingSystem.IsWindows() ? this.path.ToUpperInvariant() : this.path;
        stagingOwner = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ownerPath));
        this.diskBudgetBytes = diskBudgetBytes;
#if PERSISTENCE_TESTS
        // Seeded before any worker starts: initialization (and therefore the fault boundaries it
        // crosses) can run on a background task immediately after construction.
        FaultInjection = faultInjection;
#endif
        readQueue = Channel.CreateBounded<ReadJob>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        writeQueue = Channel.CreateBounded<WriteJob>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        // Initialization must be assigned before either worker starts: they await it to avoid
        // racing the index reconstruction.
        initialization = Task.Run(() =>
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            try { EnsureOpen(); }
            catch { }
            finally { Interlocked.Exchange(ref initTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start); }
        });
        readWorker = Task.Run(ReadWorkerAsync);
        writeWorker = Task.Run(WriteWorkerAsync);
    }

    public bool TryGet(byte[] key, out Task<byte[]?> result)
    {
        ArgumentNullException.ThrowIfNull(key);
        var completion = NewCompletion<byte[]?>();
        result = completion.Task;
        if (disposed || key.Length == 0 || key.Length > MaxKeyLength)
        {
            if (!disposed) Interlocked.Increment(ref rejected);
            completion.TrySetResult(null);
            return false;
        }
        byte[] copy = (byte[])key.Clone();
        Interlocked.Increment(ref pendingOperations);
        Interlocked.Increment(ref pendingReads);
        var job = new ReadJob
        {
            Completion = completion,
            Key = copy,
            EnqueuedTicks = System.Diagnostics.Stopwatch.GetTimestamp()
        };
        if (!readQueue.Writer.TryWrite(job))
        {
            Interlocked.Decrement(ref pendingOperations);
            Interlocked.Decrement(ref pendingReads);
            Interlocked.Increment(ref rejected);
            completion.TrySetResult(null);
            return false;
        }
        Interlocked.Increment(ref accepted);
        return true;
    }

    /// <summary>
    /// Queues a write. A false completion after a commit-slot I/O error is
    /// indeterminate: reopening may recover either valid checkpoint. The current
    /// instance fails closed after such an error. Completion is released only once the
    /// batch containing this record has committed durably.
    /// </summary>
    public bool TryPut(byte[] key, byte[] value, out Task<bool> result)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var completion = NewCompletion<bool>();
        result = completion.Task;
        if (disposed || key.Length == 0 || key.Length > MaxKeyLength || value.Length > MaxValueLength)
        {
            if (!disposed) Interlocked.Increment(ref rejected);
            completion.TrySetResult(false);
            return false;
        }
        long bytes = key.Length + value.Length + RecordHeaderSize + 32;
        if (!ReservePending(bytes)) { Interlocked.Increment(ref rejected); completion.TrySetResult(false); return false; }
        var job = new PutJob
        {
            Completion = completion,
            Key = (byte[])key.Clone(),
            Value = (byte[])value.Clone(),
            ReservedBytes = bytes,
            EnqueuedTicks = System.Diagnostics.Stopwatch.GetTimestamp()
        };
        Interlocked.Increment(ref pendingOperations);
        if (!writeQueue.Writer.TryWrite(job))
        {
            Interlocked.Decrement(ref pendingOperations);
            ReleasePending(bytes);
            Interlocked.Increment(ref rejected);
            completion.TrySetResult(false);
            return false;
        }
        Interlocked.Increment(ref accepted);
        return true;
    }

    public bool TryClear(out Task<bool> result) => SubmitWrite(new ClearJob(), out result);

    /// <summary>Returns queue admission only, not resize success. Use TrySetDiskBudget and await its result to observe completion.</summary>
    public bool SetDiskBudget(long newBudget) => TrySetDiskBudget(newBudget, out _);

    /// <summary>Queues a resize; completion is false if safe compaction cannot fit within the new budget.</summary>
    public bool TrySetDiskBudget(long newBudget, out Task<bool> result)
    {
        if (newBudget < HeaderSize + 2 * (RecordHeaderSize + 1 + 32) || disposed)
        {
            var rejected = NewCompletion<bool>();
            result = rejected.Task;
            rejected.TrySetResult(false);
            return false;
        }
        return SubmitWrite(new SetBudgetJob { NewBudget = newBudget }, out result);
    }

    /// <summary>
    /// Queues an explicit durable checkpoint. Every write is already a durable commit; this only
    /// reclaims space left by overwritten records when the live generation is at most two thirds of
    /// the file. Completion is false only when the store is unusable or compaction fails.
    /// </summary>
    public bool TryCheckpoint(out Task<bool> result)
    {
        if (disposed)
        {
            var rejected = NewCompletion<bool>();
            result = rejected.Task;
            rejected.TrySetResult(false);
            return false;
        }
        return SubmitWrite(new CheckpointJob(), out result);
    }

    private bool SubmitWrite(WriteJob job, out Task<bool> result)
    {
        var completion = NewCompletion<bool>();
        job.Completion = completion;
        job.EnqueuedTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        result = completion.Task;
        Interlocked.Increment(ref pendingOperations);
        if (!writeQueue.Writer.TryWrite(job))
        {
            Interlocked.Decrement(ref pendingOperations);
            Interlocked.Increment(ref rejected);
            completion.TrySetResult(false);
            return false;
        }
        Interlocked.Increment(ref accepted);
        return true;
    }

    private static TaskCompletionSource<T> NewCompletion<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private bool ReservePending(long bytes)
    {
        while (true)
        {
            long cur = Interlocked.Read(ref pendingBytes);
            if (cur + bytes > MaxQueuedBytes) return false;
            if (Interlocked.CompareExchange(ref pendingBytes, cur + bytes, cur) == cur) return true;
        }
    }

    private void ReleasePending(long bytes) => Interlocked.Add(ref pendingBytes, -bytes);

    private async Task ReadWorkerAsync()
    {
        // Bounded: a slow or failed initialization turn reads into misses instead of blocking the
        // render workers that requested them.
        try
        {
            await Task.WhenAny(initialization, Task.Delay(ReadInitializationWaitMs)).ConfigureAwait(false);
        }
        catch { }
        await foreach (var job in readQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            long execStart = System.Diagnostics.Stopwatch.GetTimestamp();
            Interlocked.Add(ref readWaitTicks, execStart - job.EnqueuedTicks);
            int depth = readQueue.Reader.Count;
            InterlockedExtensions.Max(ref readQueueDepthPeak, depth);
            int lane = LaneOf(job.Key);
            byte[]? value = null;
            try
            {
                FileGeneration? gen = null;
                IndexEntry? entry = null;
                // Generation and index are read under the same lock the writer uses to publish,
                // so a reader can only ever see a committed offset from the matching revision.
                indexLock.EnterReadLock();
                try
                {
                    gen = Volatile.Read(ref generation);
                    if (gen is not null && !unusable && Volatile.Read(ref replacing) == 0)
                    {
                        entries.TryGetValue(Convert.ToHexString(job.Key), out entry);
                        if (entry is not null) gen.AddRef();
                        else gen = null;
                    }
                    else gen = null;
                }
                finally { indexLock.ExitReadLock(); }

                if (gen is not null && entry is not null)
                {
                    try { value = ReadEntryValue(gen, entry, out _); }
                    finally { gen.Release(); }
                    if (value is null)
                    {
                        // Fail closed for this key only: the committed framing no longer matches
                        // what the index published, so the record is treated as a miss.
                        RemoveEntry(job.Key, entry);
                        Interlocked.Increment(ref corruptions);
                    }
                }

                if (value is null)
                {
                    Interlocked.Increment(ref laneMisses[lane]);
                    Interlocked.Increment(ref misses);
                }
                else
                {
                    Interlocked.Add(ref readBytes, value.Length);
                    Interlocked.Increment(ref laneHits[lane]);
                    Interlocked.Increment(ref hits);
                }
                job.Completion.TrySetResult(value);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref laneMisses[lane]);
                Interlocked.Increment(ref misses);
                job.Completion.TrySetException(ex);
            }
            finally
            {
                // Wait and throughput are counted over the same population (every dequeued read),
                // so a run of misses cannot inflate the per-hit wait reported in the HUD.
                Interlocked.Increment(ref readOperations);
                Interlocked.Add(ref readTicks, System.Diagnostics.Stopwatch.GetTimestamp() - execStart);
                Interlocked.Decrement(ref pendingOperations);
                Interlocked.Decrement(ref pendingReads);
            }
        }
    }

    private void RemoveEntry(byte[] key, IndexEntry observed)
    {
        indexLock.EnterWriteLock();
        try
        {
            string id = Convert.ToHexString(key);
            // Only drop the exact revision that failed to verify. Sequence numbers can be reused
            // after Clear plus a new put, so identity of the index entry is what protects a newer
            // committed value from a stale read.
            if (entries.TryGetValue(id, out var current) && ReferenceEquals(current, observed))
            {
                entries.Remove(id);
                Interlocked.Add(ref residentMetadataBytes, -(48 + current.Key.Length));
            }
        }
        finally { indexLock.ExitWriteLock(); }
    }

    private async Task WriteWorkerAsync()
    {
        try { await initialization.ConfigureAwait(false); } catch { }
        try
        {
            while (true)
            {
                if (!await writeQueue.Reader.WaitToReadAsync().ConfigureAwait(false)) break;
                var jobs = new List<WriteJob>(MaxBatchRecords);
                while (jobs.Count < MaxBatchRecords && writeQueue.Reader.TryRead(out var next)) jobs.Add(next);
                if (jobs.Count == 0) continue;

                int depth = writeQueue.Reader.Count;
                InterlockedExtensions.Max(ref writeQueueDepthPeak, depth);

                // No coalescing timer: batching is purely opportunistic over work that is already
                // queued, so a lone write pays no artificial delay and a busy lane is never slowed.
                try { ExecuteBatch(jobs); }
                catch
                {
                    // A lane must never die with callers still awaiting completion.
                    try { CleanupStaging(); } catch { unusable = true; }
                    foreach (var job in jobs)
                    {
                        if (!job.Completion.Task.IsCompleted) job.Completion.TrySetResult(false);
                    }
                }
            }
        }
        finally
        {
            // Fail anything left after shutdown so no caller can await forever.
            while (writeQueue.Reader.TryRead(out var leftover))
            {
                if (leftover is PutJob put) ReleasePending(put.ReservedBytes);
                Interlocked.Decrement(ref pendingOperations);
                if (!leftover.Completion.Task.IsCompleted) leftover.Completion.TrySetResult(false);
            }
        }
    }

    private void ExecuteBatch(List<WriteJob> jobs)
    {
        long waitNow = System.Diagnostics.Stopwatch.GetTimestamp();
        for (int i = 0; i < jobs.Count; i++)
            Interlocked.Add(ref writeWaitTicks, waitNow - jobs[i].EnqueuedTicks);

        int index = 0;
        while (index < jobs.Count)
        {
            if (jobs[index] is PutJob)
            {
                var puts = new List<PutJob>(MaxBatchRecords);
                long bytes = 0;
                while (index < jobs.Count && jobs[index] is PutJob put
                       && puts.Count < MaxBatchRecords
                       && (puts.Count == 0 || bytes + put.ReservedBytes <= MaxBatchBytes))
                {
                    puts.Add(put);
                    bytes += put.ReservedBytes;
                    index++;
                }
                ExecutePuts(puts);
            }
            else
            {
                ExecuteSingle(jobs[index]);
                index++;
            }
        }
    }

    private void ExecuteSingle(WriteJob job)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        bool ok = false;
        try
        {
            EnsureOpen();
            if (unusable || Volatile.Read(ref generation) is null) { ok = false; }
            else if (job is ClearJob)
            {
                Clear();
                ok = !unusable;
            }
            else if (job is SetBudgetJob budget)
            {
                if (Volatile.Read(ref generation)!.Writer.Length > budget.NewBudget / 2)
                    Compact(null, null, 0, budget.NewBudget / 2, budget.NewBudget);
                if (!unusable)
                {
                    Volatile.Write(ref diskBudgetBytes, budget.NewBudget);
                    ok = true;
                }
            }
            else if (job is CheckpointJob)
            {
                long live = HeaderSize;
                indexLock.EnterReadLock();
                try { foreach (var entry in entries.Values) live += RecordSize(entry.KeyLength, entry.StoredLength); }
                finally { indexLock.ExitReadLock(); }
                var gen = Volatile.Read(ref generation)!;
                if (gen.Writer.Length <= live + live / 2) ok = true;
                else
                {
                    Compact(null, null, 0, Volatile.Read(ref diskBudgetBytes) / 2);
                    ok = !unusable;
                }
            }
        }
        catch
        {
            try { CleanupStaging(); } catch { unusable = true; }
            ok = false;
        }
        finally
        {
            Interlocked.Decrement(ref pendingOperations);
            Interlocked.Add(ref writeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
        }
        job.Completion.TrySetResult(ok);
    }

    private void ExecutePuts(List<PutJob> puts)
    {
        if (puts.Count == 0) return;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        var encoded = new List<(PutJob Job, EncodedValue Value)>(puts.Count);
        bool committed = false;
        try
        {
            // A store that has failed closed can accept nothing: reject before paying for
            // compression, which is the expensive part of a put.
            if (unusable) return;
            EnsureOpen();
            if (unusable || Volatile.Read(ref generation) is null)
                return;
            foreach (var put in puts) encoded.Add((put, EncodeValue(put.Value)));
            long usable = DiskBudgetBytes / 2;
            long need = 0;
            foreach (var item in encoded) need += RecordSize(item.Job.Key.Length, item.Value.Bytes.Length);
            if (end + need > usable)
            {
                // Budget pressure: fall back to one record at a time so each compaction decision
                // is taken against the live generation. Ordering is preserved.
                foreach (var item in encoded) ExecuteSinglePut(item.Job, item.Value);
                committed = true;
                return;
            }
            AppendAndCommit(encoded);
            committed = true;
        }
        catch
        {
            // Staging from an interrupted compaction/clear is uncommitted and safe to reclaim.
            try { CleanupStaging(); } catch { unusable = true; }
            committed = false;
        }
        finally
        {
            Interlocked.Add(ref writeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
            // Every accepted job must be settled and released, including ones that were never
            // encoded because compression threw partway through the group.
            foreach (var job in puts)
            {
                Interlocked.Decrement(ref pendingOperations);
                ReleasePending(job.ReservedBytes);
            }
            if (committed)
            {
                // Records already published by the individual fallback have been counted there.
                int counted = 0;
                foreach (var item in encoded)
                {
                    if (item.Job.Completion.Task.IsCompleted) continue;
                    Interlocked.Increment(ref writes);
                    Interlocked.Increment(ref writeOperations);
                    Interlocked.Add(ref writeBytes, item.Job.Key.Length + item.Job.Value.Length);
                    Interlocked.Increment(ref laneWrites[LaneOf(item.Job.Key)]);
                    counted++;
                }
                if (counted > 0)
                {
                    Interlocked.Increment(ref writeBatches);
                    Interlocked.Add(ref writeBatchRecords, counted);
                }
                // Accounting and reservations are complete before any caller resumes.
                foreach (var item in encoded)
                {
                    if (!item.Job.Completion.Task.IsCompleted)
                        item.Job.Completion.TrySetResult(true);
                }
            }
            else
            {
                foreach (var job in puts)
                {
                    if (!job.Completion.Task.IsCompleted)
                        job.Completion.TrySetResult(false);
                }
            }
        }
    }

    private void ExecuteSinglePut(PutJob job, EncodedValue encoded)
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        bool ok = false;
        try
        {
            // Fail closed without opening or searching a store that can never accept a write.
            if (unusable) { ok = false; }
            else
            {
                EnsureOpen();
                var gen = Volatile.Read(ref generation);
                if (unusable || gen is null) { ok = false; }
                else
                {
                    long recSize = RecordSize(job.Key.Length, encoded.Bytes.Length);
                    long usable = DiskBudgetBytes / 2;
                    if (end + recSize > usable)
                    {
                        long compactStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        try { Compact(job.Key, encoded, recSize, usable); }
                        finally { Interlocked.Add(ref compactionTicks, System.Diagnostics.Stopwatch.GetTimestamp() - compactStart); }
                        ok = !unusable;
                    }
                    else
                    {
                        AppendAndCommit([(job, encoded)]);
                        ok = true;
                    }
                }
            }
        }
        catch
        {
            try { CleanupStaging(); } catch { unusable = true; }
            ok = false;
        }
        finally
        {
            Interlocked.Add(ref writeTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
            if (ok)
            {
                Interlocked.Increment(ref writes);
                Interlocked.Increment(ref writeOperations);
                Interlocked.Add(ref writeBytes, job.Key.Length + job.Value.Length);
                Interlocked.Increment(ref laneWrites[LaneOf(job.Key)]);
                Interlocked.Increment(ref writeBatches);
                Interlocked.Increment(ref writeBatchRecords);
            }
        }
        job.Completion.TrySetResult(ok);
    }

    /// <summary>
    /// Appends every record, flushes once, writes a single durable commit checkpoint for the whole
    /// batch, then publishes the index. Nothing is visible to readers before the commit succeeds.
    /// </summary>
    private void AppendAndCommit(List<(PutJob Job, EncodedValue Value)> encoded)
    {
        var gen = Volatile.Read(ref generation)
            ?? throw new InvalidOperationException("Store not open.");
        long pos = end;
        var offsets = new long[encoded.Count];
        for (int i = 0; i < encoded.Count; i++)
        {
            offsets[i] = pos;
            WriteRecord(gen.Writer, encoded[i].Job.Key, encoded[i].Value, ref pos);
        }
        gen.Writer.Flush(true);
        Interlocked.Exchange(ref diskUsageBytes, gen.Writer.Length);

        // A failure here leaves the appended bytes uncommitted, so the previous checkpoint stays
        // authoritative and the store remains usable. It is intentionally outside the slot guard.
        InjectFault("before-commit-slot");
        long commitStart = System.Diagnostics.Stopwatch.GetTimestamp();
        long serial = commitSerial + 1;
        int slot = 1 - commitSlot;
        try
        {
            gen.Writer.Position = SlotOffset + slot * SlotSize;
            gen.Writer.Write(MakeSlot(serial, pos), 0, SlotSize);
            InjectFault("after-commit-slot-write");
            gen.Writer.Flush(true);
        }
        catch
        {
            // The slot may have reached disk despite an error. Do not publish another commit
            // until the store is reopened and recovery chooses it.
            unusable = true;
            throw;
        }
        finally
        {
            Interlocked.Add(ref writeCommitTicks, System.Diagnostics.Stopwatch.GetTimestamp() - commitStart);
            Interlocked.Exchange(ref diskUsageBytes, gen.Writer.Length);
        }

        indexLock.EnterWriteLock();
        try
        {
            for (int i = 0; i < encoded.Count; i++)
            {
                var (job, value) = encoded[i];
                string id = Convert.ToHexString(job.Key);
                if (entries.TryGetValue(id, out var old)) Interlocked.Add(ref residentMetadataBytes, -(48 + old.Key.Length));
                entries[id] = new IndexEntry((byte[])job.Key.Clone(), offsets[i], job.Key.Length,
                    value.Bytes.Length, job.Value.Length, value.Flags, ++sequence);
                Interlocked.Add(ref residentMetadataBytes, 48 + job.Key.Length);
            }
            end = pos;
            commitSerial = serial;
            commitSlot = slot;
        }
        finally { indexLock.ExitWriteLock(); }
        // Counting and completion are owned by the caller so reservations, counters and the
        // caller-visible result are published together.
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        readQueue.Writer.TryComplete();
        writeQueue.Writer.TryComplete();
        // Drain both lanes before touching the file: queued writes are already accepted and must
        // commit or fail explicitly, and readers must finish before their handle is retired.
        try { await writeWorker.ConfigureAwait(false); } catch { }
        try { await readWorker.ConfigureAwait(false); } catch { }
        try { await initialization.ConfigureAwait(false); } catch { }
        var gen = Interlocked.Exchange(ref generation, null);
        file = null;
        gen?.Dispose();
    }

    // Staging uses a destination-bound marker. Unknown or partially marked
    // files are never intentionally overwritten or removed. Validation and
    // deletion are separate filesystem operations; the owning directory must
    // not be mutated concurrently by untrusted processes.
    private void CleanupStaging()
    {
        string temp = path + ".tmp";
        if (Directory.Exists(temp)) throw new IOException("Cache staging path is a directory.");
        if (!File.Exists(temp)) return;
        byte[] header = new byte[56];
        using (var staging = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (staging.Read(header, 0, header.Length) != header.Length ||
                !((header.AsSpan(0, 8).SequenceEqual(Magic) && header.AsSpan(8, 16).SequenceEqual(StagingMarker)) ||
                  (header.AsSpan(0, 8).SequenceEqual(EighthMagic) && header.AsSpan(8, 16).SequenceEqual(EighthStagingMarker)) ||
                  (header.AsSpan(0, 8).SequenceEqual(SeventhMagic) && header.AsSpan(8, 16).SequenceEqual(SeventhStagingMarker))) ||
                !header.AsSpan(24, 32).SequenceEqual(stagingOwner))
                throw new IOException("Cache staging file ownership cannot be established.");
        }
        File.Delete(temp);
    }

    private FileStream CreateStaging()
    {
        var staging = new FileStream(path + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            byte[] header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            StagingMarker.CopyTo(header, 8);
            stagingOwner.CopyTo(header, 24);
            staging.Write(header);
            staging.Flush(true);
            InjectFault("after-staging-created");
            staging.Position = 0;
            return staging;
        }
        catch
        {
            staging.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens the file and reconstructs the committed index. Runs once on the initialization task
    /// and is also called by the write lane to recover a closed generation; it never blocks a
    /// reader, which only observes the pointer the writer publishes.
    /// </summary>
    private void EnsureOpen()
    {
        if (Volatile.Read(ref generation) is not null || unusable && disposed) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // FileShare.Read lets the read lane open its own handle; FileShare.Delete keeps a
        // compaction replacement from being blocked by a live reader.
        var writer = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.Read | FileShare.Delete);
        Interlocked.Exchange(ref diskUsageBytes, writer.Length);
        try { CleanupStaging(); }
        catch
        {
            try { writer.Dispose(); } catch { }
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }

        FileGeneration gen;
        try { gen = new FileGeneration(writer); }
        catch
        {
            try { writer.Dispose(); } catch { }
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }

        if (writer.Length == 0)
        {
            var empty = new Dictionary<string, IndexEntry>();
            try
            {
                WriteHeaderEmpty(gen);
                PublishGeneration(gen, empty, HeaderSize, 1, 0);
            }
            catch
            {
                // Publication owns the generation from here; on failure nothing adopted it.
                gen.Dispose();
                unusable = true;
                Interlocked.Increment(ref corruptions);
            }
            return;
        }

        byte[] magic = new byte[8];
        if (!TryReadAt(gen.Writer.SafeFileHandle, 0, magic))
        {
            gen.Dispose();
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }
        if (magic.AsSpan().SequenceEqual(LegacyMagic) ||
            magic.AsSpan().SequenceEqual(FifthMagic) ||
            magic.AsSpan().SequenceEqual(PreviousMagic) ||
            magic.AsSpan().SequenceEqual(SeventhMagic) ||
            magic.AsSpan().SequenceEqual(EighthMagic))
        {
            // On failure the replacement publishes nothing, so the half-opened generation must be
            // released here or its handles keep the file locked after the store is disposed.
            if (!ReplaceWithEmpty(gen)) gen.Dispose();
            return;
        }

        byte[] header = new byte[HeaderSize];
        if (!TryReadAt(gen.Writer.SafeFileHandle, 0, header) || !header.AsSpan(0, 8).SequenceEqual(Magic))
        {
            // Unknown (including newer) version: leave the file untouched and fail closed rather
            // than risking an incompatible rewrite.
            gen.Dispose();
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }

        // Recover the highest valid slot. A damaged latest slot rolls back to the previous
        // checkpoint, which may return an older product for the same key. Callers must include
        // every dependency and product version in immutable content-addressed keys. The damaged
        // write is not durable.
        if (!TryFindCheckpoint(header, writer.Length, out long serial, out long committedEnd, out int slotIndex) ||
            !TryScanCommitted(gen, committedEnd, out var loaded))
        {
            // A damaged committed record may have replaced an earlier value. Do not expose any
            // earlier entry when the remaining committed log is unknown.
            gen.Dispose();
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }
        // Any uncommitted tail from an interrupted append is deliberately left in place: recovery
        // must not rewrite the file, and the previous checkpoint stays authoritative. Compaction
        // measures headroom against the committed extent instead of the physical length so that
        // tail cannot block space reclamation.
        try { PublishGeneration(gen, loaded, committedEnd, serial, slotIndex); }
        catch
        {
            gen.Dispose();
            unusable = true;
            Interlocked.Increment(ref corruptions);
        }
    }

    private void PublishGeneration(FileGeneration gen, Dictionary<string, IndexEntry> loaded,
        long committedEnd, long serial, int slot)
    {
        indexLock.EnterWriteLock();
        try
        {
            var previous = generation;
            entries = loaded;
            Interlocked.Exchange(ref residentMetadataBytes, loaded.Sum(e => 48L + e.Key.Length));
            // Sequence numbers are assigned per committed record, not per distinct key: a log with
            // replacements holds fewer entries than its highest sequence. Resuming from the entry
            // count would hand new products a sequence older than surviving records.
            sequence = loaded.Count == 0 ? 0 : loaded.Values.Max(e => e.Sequence);
            end = committedEnd;
            commitSerial = serial;
            commitSlot = slot;
            Volatile.Write(ref generation, gen);
            file = gen.Writer;
            unusable = false;
            previous?.Retire();
        }
        finally { indexLock.ExitWriteLock(); }
    }

    private static bool TryFindCheckpoint(ReadOnlySpan<byte> header, long fileLength,
        out long serial, out long committedEnd, out int slotIndex)
    {
        long bestSerial = 0, bestEnd = 0;
        int bestSlot = -1;
        for (int i = 0; i < 2; i++)
        {
            var slot = header.Slice(SlotOffset + i * SlotSize, SlotSize);
            long candidateSerial = BinaryPrimitives.ReadInt64LittleEndian(slot[..8]);
            long candidateEnd = BinaryPrimitives.ReadInt64LittleEndian(slot.Slice(8, 8));
            if (candidateSerial <= bestSerial || candidateEnd < HeaderSize || candidateEnd > fileLength)
                continue;
            byte[] input = new byte[24];
            Magic.CopyTo(input, 0);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8, 8), candidateSerial);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16, 8), candidateEnd);
            if (!slot.Slice(16, DigestSize).SequenceEqual(SHA256.HashData(input)))
                continue;
            bestSerial = candidateSerial;
            bestEnd = candidateEnd;
            bestSlot = i;
        }
        serial = bestSerial;
        committedEnd = bestEnd;
        slotIndex = bestSlot < 0 ? 0 : bestSlot;
        return bestSlot >= 0;
    }

    /// <summary>
    /// Rebuilds the index from committed framing. Only record headers and keys are read; values
    /// are never loaded here. The key hash binds the index to the key so a damaged committed
    /// replacement cannot be mistaken for the older value it superseded.
    /// </summary>
    private bool TryScanCommitted(FileGeneration gen, long committedEnd, out Dictionary<string, IndexEntry> result)
    {
        result = new Dictionary<string, IndexEntry>();
        long pos = HeaderSize;
        int sequence = 0;
        var handle = gen.Writer.SafeFileHandle;
        byte[] rh = new byte[RecordHeaderSize];
        while (pos < committedEnd)
        {
            if (pos + RecordHeaderSize > committedEnd) return false;
            if (!TryReadAt(handle, pos, rh)) return false;
            if (!SHA256.HashData(rh.AsSpan(0, FramingSize)).AsSpan().SequenceEqual(rh.AsSpan(FramingSize, DigestSize)))
                return false;
            uint kl = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(0, 4));
            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(4, 4));
            uint decoded = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(8, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(12, 4));
            if (kl == 0 || kl > MaxKeyLength || stored > MaxValueLength || decoded > MaxValueLength ||
                flags > 1 || (flags == 0 && stored != decoded)) return false;
            long recordSize = RecordHeaderSize + (long)kl + stored + DigestSize;
            if (pos + recordSize > committedEnd) return false;
            byte[] key = new byte[kl];
            if (!TryReadAt(handle, pos + RecordHeaderSize, key)) return false;
            if (!SHA256.HashData(key).AsSpan().SequenceEqual(rh.AsSpan(KeyHashOffset, KeyHashSize)))
                return false;
            result[Convert.ToHexString(key)] =
                new IndexEntry(key, pos, (int)kl, (int)stored, (int)decoded, (int)flags, ++sequence);
            pos += recordSize;
        }
        return pos == committedEnd;
    }

    /// <summary>
    /// Atomically replaces a known-incompatible disposable cache file with an empty LRPROD09
    /// generation. If replacement cannot be completed safely the old file is left untouched and
    /// the store fails closed. Returns false when the caller must release the supplied generation.
    /// </summary>
    private bool ReplaceWithEmpty(FileGeneration oldGen)
    {
        string temp = path + ".tmp";
        try
        {
            if (oldGen.Writer.Length + HeaderSize > DiskBudgetBytes)
                throw new IOException("Insufficient budget for legacy replacement.");
            byte[] header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            StagingMarker.CopyTo(header, 8);
            MakeSlot(1, HeaderSize).CopyTo(header, SlotOffset);
            stagingOwner.CopyTo(header, 24);
            using (var replacement = CreateStaging())
            {
                replacement.Write(header, 0, header.Length);
                replacement.Flush(true);
            }
            oldGen.Writer.Dispose();
            oldGen.Retire();
            File.Move(temp, path, overwrite: true);
            var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                FileShare.Read | FileShare.Delete);
            Interlocked.Exchange(ref diskUsageBytes, writer.Length);
            var fresh = new FileGeneration(writer);
            try { PublishGeneration(fresh, new Dictionary<string, IndexEntry>(), HeaderSize, 1, 0); }
            catch
            {
                // Publication owns the new generation only if it succeeded.
                fresh.Dispose();
                throw;
            }
            return true;
        }
        catch
        {
            try { CleanupStaging(); } catch { }
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return false;
        }
    }

    private static void WriteHeaderEmpty(FileGeneration gen)
    {
        var writer = gen.Writer;
        byte[] header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        MakeSlot(1, HeaderSize).CopyTo(header, SlotOffset);
        writer.Position = 0;
        writer.Write(header, 0, header.Length);
        writer.SetLength(HeaderSize);
        writer.Flush(true);
    }

    private static byte[] MakeSlot(long serial, long committedEnd)
    {
        byte[] slot = new byte[SlotSize];
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(0, 8), serial);
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(8, 8), committedEnd);
        byte[] input = new byte[24];
        Magic.CopyTo(input, 0);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8, 8), serial);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16, 8), committedEnd);
        SHA256.HashData(input).CopyTo(slot, 16);
        return slot;
    }

    private static bool TryReadAt(SafeFileHandle handle, long offset, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = RandomAccess.Read(handle, buffer[read..], offset + read);
            if (count <= 0) return false;
            read += count;
        }
        return true;
    }

    /// <summary>Verifies and decodes one committed record using positional reads.</summary>
    private static byte[]? ReadEntryValue(FileGeneration gen, IndexEntry entry, out byte[]? verifiedDigest)
    {
        verifiedDigest = null;
        var handle = gen.ReadHandle;
        byte[] rh = new byte[RecordHeaderSize];
        if (!TryReadAt(handle, entry.Offset, rh)) return null;
        if (!SHA256.HashData(rh.AsSpan(0, FramingSize)).AsSpan().SequenceEqual(rh.AsSpan(FramingSize, DigestSize)))
            return null;
        uint kl = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(0, 4));
        uint stored = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(4, 4));
        uint decoded = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(8, 4));
        uint flags = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(12, 4));
        if (kl == 0 || kl != entry.KeyLength || stored != entry.StoredLength ||
            decoded != entry.ValueLength || flags != entry.Flags) return null;
        byte[] key = new byte[kl];
        if (!TryReadAt(handle, entry.Offset + RecordHeaderSize, key)) return null;
        if (!key.AsSpan().SequenceEqual(entry.Key) ||
            !SHA256.HashData(key).AsSpan().SequenceEqual(rh.AsSpan(KeyHashOffset, KeyHashSize)))
            return null;
        byte[] value = new byte[stored];
        if (!TryReadAt(handle, entry.Offset + RecordHeaderSize + kl, value)) return null;
        byte[] hash = new byte[DigestSize];
        if (!TryReadAt(handle, entry.Offset + RecordHeaderSize + kl + stored, hash)) return null;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(rh);
        hasher.AppendData(key);
        hasher.AppendData(value);
        if (!hasher.GetHashAndReset().AsSpan().SequenceEqual(hash)) return null;
        if (flags == 0) { verifiedDigest = hash; return value; }
        try
        {
            using var input = new MemoryStream(value, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            byte[] output = new byte[decoded];
            int offset = 0;
            while (offset < output.Length)
            {
                int count = deflate.Read(output, offset, output.Length - offset);
                if (count == 0) return null;
                offset += count;
            }
            if (deflate.ReadByte() != -1) return null;
            verifiedDigest = hash;
            return output;
        }
        catch (InvalidDataException) { return null; }
    }

    /// <summary>
    /// Rewrites the live set into a staging file, verifies every copied byte against the digest it
    /// was read with, then replaces the file and republishes the index. The old generation is
    /// retired, not disposed out from under readers.
    /// </summary>
    private void Compact(byte[]? newKey, EncodedValue? newValue, long newRecSize, long usable, long? budget = null)
    {
        var oldGen = Volatile.Read(ref generation);
        if (oldGen is null) throw new InvalidOperationException("Store not open.");
        if (HeaderSize + newRecSize > usable)
            throw new IOException("Record exceeds the usable cache budget.");

        // Selection uses the smallest of: the usable extent, the room left in the overall budget
        // once the replacement coexists with the current file, and a headroom margin so an
        // automatic compaction does not fill the new generation to the exact trigger point.
        long budgetLimit = budget ?? Volatile.Read(ref diskBudgetBytes);
        // Reclaim any uncommitted tail first: compaction rewrites the file anyway, and otherwise
        // that tail would count against the peak-disk budget while staging grows.
        if (oldGen.Writer.Length > end)
        {
            oldGen.Writer.SetLength(end);
            oldGen.Writer.Flush(true);
            Interlocked.Exchange(ref diskUsageBytes, oldGen.Writer.Length);
        }
        long oldLength = oldGen.Writer.Length;
        long combinedLimit = Math.Max(HeaderSize + newRecSize, budgetLimit - oldLength);
        long target = Math.Min(usable, combinedLimit);
        // Leave ~10% append headroom after an automatic compaction (#19).
        if (newKey is not null) target = Math.Min(target, target * 9 / 10);

        // Select survivors (newest revision per key wins) under the index lock, then do all I/O
        // with that snapshot so readers never enumerate a dictionary we are mutating.
        List<IndexEntry> ordered;
        indexLock.EnterReadLock();
        try
        {
            var candidates = entries.Values.OrderByDescending(e => e.Sequence).ToList();
            var selected = new List<IndexEntry>();
            long used = HeaderSize + newRecSize;
            foreach (var e in candidates)
            {
                // The replacement supersedes this key; copying the old revision too only wastes
                // capacity and can evict an unrelated live record (#17).
                if (newKey is not null && e.Key.AsSpan().SequenceEqual(newKey)) continue;
                long sz = RecordSize(e.KeyLength, e.StoredLength);
                if (used + sz > target) continue;
                selected.Add(e);
                used += sz;
            }
            ordered = selected.OrderBy(e => e.Sequence).ToList();
        }
        finally { indexLock.ExitReadLock(); }

        long liveSize = HeaderSize + newRecSize;
        foreach (var entry in ordered) liveSize += RecordSize(entry.KeyLength, entry.StoredLength);
        if (oldLength + liveSize > budgetLimit)
            throw new IOException("budget too small for compaction");

        string temp = path + ".tmp";
        using (var staging = CreateStaging())
        {
            byte[] header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            StagingMarker.CopyTo(header, 8);
            stagingOwner.CopyTo(header, 24);
            staging.Write(header, 0, header.Length);
            long pos = HeaderSize;
            foreach (var entry in ordered)
            {
                InjectFault("before-compaction-read");
                var value = ReadEntryValue(oldGen, entry, out var verifiedDigest);
                if (value is null)
                {
                    Interlocked.Increment(ref corruptions);
                    continue;
                }
                InjectFault("before-compaction-copy");
                CopyVerifiedRecord(oldGen, staging, entry, verifiedDigest!, ref pos);
            }
            if (newKey is not null)
            {
                WriteRecord(staging, newKey, newValue!, ref pos);
            }
            byte[] hdr = new byte[HeaderSize];
            Magic.CopyTo(hdr, 0);
            StagingMarker.CopyTo(hdr, 8);
            stagingOwner.CopyTo(hdr, 24);
            MakeSlot(1, pos).CopyTo(hdr, SlotOffset);
            staging.Position = 0;
            staging.Write(hdr, 0, HeaderSize);
            staging.Flush(true);
            staging.SetLength(pos);
        }

        // Close our writer before the move; readers keep their own handle (opened with
        // FileShare.Delete) until the replacement is published and they release it.
        // Windows refuses to replace a file that still has open handles, so first stop admitting
        // reads on this generation and wait (bounded) for the in-flight ones to release. No lock
        // is held while the rename or the reload runs.
        // Stop admitting reads on this generation while holding the index write lock: the read
        // lane takes its reference inside the read lock, so no reader can slip past the flag and
        // then have its handle retired beneath it.
        indexLock.EnterWriteLock();
        try { Volatile.Write(ref replacing, 1); }
        finally { indexLock.ExitWriteLock(); }
        try
        {
            WaitForReaders(oldGen, 2000);
            // No reader can pin this generation any more and the in-flight ones have released,
            // so the read handle can be closed before the rename.
            oldGen.Retire();
            oldGen.Writer.Dispose();
            try
            {
                InjectFault("before-compaction-move");
                File.Move(temp, path, true);
            }
            catch
            {
                try { CleanupStaging(); } catch { unusable = true; }
                ReopenAfterFailedCompaction();
                throw;
            }

            FileGeneration newGen;
            try
            {
                var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.Read | FileShare.Delete);
                Interlocked.Exchange(ref diskUsageBytes, writer.Length);
                newGen = new FileGeneration(writer);
                try
                {
                    // Expose the replacement before the reload boundary so a reload failure is
                    // observed against the new bytes, matching the recovery contract.
                    indexLock.EnterWriteLock();
                    try { file = writer; }
                    finally { indexLock.ExitWriteLock(); }
                    InjectFault("before-replacement-reload");
                    if (!TryAdvanceIndex(newGen, out var loaded, out long committedEnd, out long serial, out int slot))
                        throw new IOException("Replacement cache checkpoint is invalid.");
                    PublishGeneration(newGen, loaded, committedEnd, serial, slot);
                }
                catch
                {
                    // The replacement never became the published generation; release its handles.
                    newGen.Dispose();
                    throw;
                }
            }
            catch
            {
                try { CleanupStaging(); } catch { unusable = true; }
                // The old generation was retired before the move and the replacement never
                // published, so nothing valid is reachable: drop the pointer instead of leaving a
                // closed generation advertised as ready.
                InvalidatePublishedGeneration();
                throw;
            }
        }
        finally
        {
            Volatile.Write(ref replacing, 0);
        }
        try { CleanupStaging(); } catch { unusable = true; }
        Interlocked.Increment(ref evictions);
    }

    /// <summary>Waits for in-flight reads on a generation to release their reference.</summary>
    private static void WaitForReaders(FileGeneration gen, int timeoutMs)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (gen.Refs > 0 && clock.ElapsedMilliseconds < timeoutMs)
            Thread.Sleep(0);
    }

    private void ReopenAfterFailedCompaction()
    {
        try
        {
            var writer = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.Read | FileShare.Delete);
            Interlocked.Exchange(ref diskUsageBytes, writer.Length);
            var gen = new FileGeneration(writer);
            try
            {
                if (TryAdvanceIndex(gen, out var loaded, out long committedEnd, out long serial, out int slot))
                {
                    PublishGeneration(gen, loaded, committedEnd, serial, slot);
                    return;
                }
            }
            catch
            {
                // Index construction threw rather than reporting a bad generation; release it.
                gen.Dispose();
                throw;
            }
            gen.Dispose();
            InvalidatePublishedGeneration();
        }
        catch
        {
            InvalidatePublishedGeneration();
        }
    }

    /// <summary>
    /// Drops a published generation that can no longer serve reads because its handles were
    /// retired by a failed replacement. Without this the pointer would keep advertising a closed
    /// generation as ready and block any recovery attempt.
    /// </summary>
    private void InvalidatePublishedGeneration()
    {
        indexLock.EnterWriteLock();
        try
        {
            generation = null;
            file = null;
            unusable = true;
        }
        finally { indexLock.ExitWriteLock(); }
        Interlocked.Increment(ref corruptions);
    }

    private bool TryAdvanceIndex(FileGeneration gen, out Dictionary<string, IndexEntry> loaded,
        out long committedEnd, out long serial, out int slot)
    {
        loaded = new Dictionary<string, IndexEntry>();
        committedEnd = HeaderSize;
        serial = 0;
        slot = 0;
        byte[] header = new byte[HeaderSize];
        if (!TryReadAt(gen.Writer.SafeFileHandle, 0, header) || !header.AsSpan(0, 8).SequenceEqual(Magic))
            return false;
        if (!TryFindCheckpoint(header, gen.Writer.Length, out serial, out committedEnd, out slot))
            return false;
        return TryScanCommitted(gen, committedEnd, out loaded);
    }

    private void Clear(bool requireBudget = true)
    {
        var oldGen = Volatile.Read(ref generation);
        if (oldGen is null) throw new InvalidOperationException("Store not open.");
        string temp = path + ".tmp";
        if (requireBudget && oldGen.Writer.Length + HeaderSize > Volatile.Read(ref diskBudgetBytes))
            throw new IOException("Insufficient cache budget for a crash-safe clear.");
        byte[] header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        StagingMarker.CopyTo(header, 8);
        stagingOwner.CopyTo(header, 24);
        MakeSlot(1, HeaderSize).CopyTo(header, SlotOffset);
        using (var replacement = CreateStaging())
        {
            replacement.Write(header);
            replacement.Flush(true);
        }
        // Stop admitting reads on this generation while holding the index write lock: the read
        // lane takes its reference inside the read lock, so no reader can slip past the flag and
        // then have its handle retired beneath it.
        indexLock.EnterWriteLock();
        try { Volatile.Write(ref replacing, 1); }
        finally { indexLock.ExitWriteLock(); }
        try
        {
            WaitForReaders(oldGen, 2000);
            oldGen.Retire();
            oldGen.Writer.Dispose();
            try
            {
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                var writer = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.Read | FileShare.Delete);
                Interlocked.Exchange(ref diskUsageBytes, writer.Length);
                var gen = new FileGeneration(writer);
                if (TryAdvanceIndex(gen, out var loaded, out long committedEnd, out long serial, out int slot))
                    PublishGeneration(gen, loaded, committedEnd, serial, slot);
                else
                {
                    gen.Dispose();
                    // The old generation was retired before the move, so nothing valid is
                    // published now: advertise the failure instead of a disposed handle.
                    generation = null;
                    file = null;
                    unusable = true;
                    Interlocked.Increment(ref corruptions);
                    throw new IOException("Cleared cache checkpoint is invalid.");
                }
                try { CleanupStaging(); } catch { unusable = true; }
            }
        }
        finally
        {
            Volatile.Write(ref replacing, 0);
        }
    }

    private static long RecordSize(int keyLength, int valueLength) =>
        RecordHeaderSize + (long)keyLength + valueLength + DigestSize;

    private void CopyVerifiedRecord(FileGeneration source, Stream destination, IndexEntry entry,
        byte[] verifiedDigest, ref long pos)
    {
        var handle = source.ReadHandle;
        byte[] header = new byte[RecordHeaderSize];
        if (!TryReadAt(handle, entry.Offset, header)) throw new EndOfStreamException("Compaction source truncated.");
        byte[] key = new byte[entry.KeyLength];
        if (!TryReadAt(handle, entry.Offset + RecordHeaderSize, key)) throw new EndOfStreamException("Compaction source truncated.");
        if (!SHA256.HashData(header.AsSpan(0, FramingSize)).AsSpan().SequenceEqual(header.AsSpan(FramingSize, DigestSize)) ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != entry.KeyLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4)) != entry.StoredLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4)) != entry.ValueLength ||
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4)) != entry.Flags ||
            !key.AsSpan().SequenceEqual(entry.Key) ||
            !SHA256.HashData(key).AsSpan().SequenceEqual(header.AsSpan(KeyHashOffset, KeyHashSize)))
        {
            Interlocked.Increment(ref corruptions);
            throw new InvalidDataException("Compaction source framing changed.");
        }
        destination.Position = pos;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(header);
        hash.AppendData(key);
        destination.Write(header);
        destination.Write(key);
        byte[] buffer = new byte[8192];
        int remaining = entry.StoredLength;
        long cursor = entry.Offset + RecordHeaderSize + entry.KeyLength;
        while (remaining > 0)
        {
            int count = Math.Min(remaining, buffer.Length);
            if (!TryReadAt(handle, cursor, buffer.AsSpan(0, count)))
                throw new EndOfStreamException("Compaction source truncated.");
            hash.AppendData(buffer.AsSpan(0, count));
            destination.Write(buffer, 0, count);
            cursor += count;
            remaining -= count;
            InjectFault("during-compaction-copy");
        }
        byte[] digest = new byte[DigestSize];
        if (!TryReadAt(handle, cursor, digest)) throw new EndOfStreamException("Compaction source truncated.");
        if (!hash.GetHashAndReset().AsSpan().SequenceEqual(digest) ||
            !digest.AsSpan().SequenceEqual(verifiedDigest))
        {
            Interlocked.Increment(ref corruptions);
            throw new InvalidDataException("Compaction source payload changed.");
        }
        destination.Write(digest);
        pos += RecordSize(entry.KeyLength, entry.StoredLength);
    }

    private static EncodedValue EncodeValue(byte[] value)
    {
        if (value.Length < 256) return new EncodedValue(value, value.Length, 0);
        using var output = new MemoryStream();
        using (var compressor = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
            compressor.Write(value);
        return output.Length < value.Length
            ? new EncodedValue(output.ToArray(), value.Length, 1)
            : new EncodedValue(value, value.Length, 0);
    }

    private static void WriteRecord(Stream f, byte[] key, EncodedValue value, ref long pos)
    {
        f.Position = pos;
        byte[] rh = new byte[RecordHeaderSize];
        BinaryPrimitives.WriteUInt32LittleEndian(rh.AsSpan(0, 4), (uint)key.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(rh.AsSpan(4, 4), (uint)value.Bytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(rh.AsSpan(8, 4), (uint)value.DecodedLength);
        BinaryPrimitives.WriteUInt32LittleEndian(rh.AsSpan(12, 4), (uint)value.Flags);
        SHA256.HashData(key).CopyTo(rh, KeyHashOffset);
        SHA256.HashData(rh.AsSpan(0, FramingSize)).CopyTo(rh, FramingSize);
        f.Write(rh, 0, rh.Length);
        f.Write(key, 0, key.Length);
        f.Write(value.Bytes, 0, value.Bytes.Length);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(rh);
        hasher.AppendData(key);
        hasher.AppendData(value.Bytes);
        f.Write(hasher.GetHashAndReset(), 0, DigestSize);
        pos += RecordSize(key.Length, value.Bytes.Length);
    }

    private long EstimateMetadataBytes() => Interlocked.Read(ref residentMetadataBytes);
}

internal static class InterlockedExtensions
{
    /// <summary>Raise <paramref name="target"/> to <paramref name="value"/> without a lock.</summary>
    public static void Max(ref long target, long value)
    {
        long current = Interlocked.Read(ref target);
        while (value > current)
        {
            long observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current) return;
            current = observed;
        }
    }
}
