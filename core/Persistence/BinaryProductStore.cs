using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace LunarRay.Persistence;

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
    private readonly int queueCapacity;
    private long diskBudgetBytes;
    private readonly Channel<Action> queue;
    private readonly Task worker;
    private readonly Dictionary<string, IndexEntry> entries = new();
    private FileStream? file;
    private long end;
    private long sequence;
    private long commitSerial;
    private int commitSlot;
    private bool unusable;
    private bool disposed;
    private long accepted, rejected, hits, misses, writes, evictions, corruptions;
    private long readOperations, writeOperations, readBytes, writeBytes;
    private long readTicks, writeTicks;
    private int pendingOperations;
    private long pendingBytes;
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
        long ReadTicks, long WriteTicks);

    public StoreMetrics Metrics => new(
        Interlocked.Read(ref accepted), Interlocked.Read(ref rejected),
        Interlocked.Read(ref hits), Interlocked.Read(ref misses),
        Interlocked.Read(ref writes), Interlocked.Read(ref evictions),
        Interlocked.Read(ref corruptions),
        Interlocked.Read(ref readOperations), Interlocked.Read(ref writeOperations),
        Interlocked.Read(ref readBytes), Interlocked.Read(ref writeBytes),
        Interlocked.Read(ref readTicks), Interlocked.Read(ref writeTicks));

    public long DiskBudgetBytes => Volatile.Read(ref diskBudgetBytes);
    public long DiskUsageBytes => Interlocked.Read(ref diskUsageBytes);
    public int PendingOperations => Volatile.Read(ref pendingOperations);
    public long PendingBytes => Interlocked.Read(ref pendingBytes);
    public long ResidentMetadataBytes => Interlocked.Read(ref residentMetadataBytes);
    /// <summary>Last worker-observed file length exceeds the configured budget. Call TrySetDiskBudget to attempt a safe shrink.</summary>
    public bool IsOverBudget => Interlocked.Read(ref diskUsageBytes) > DiskBudgetBytes;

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

    private sealed record IndexEntry(byte[] Key, long Offset, int KeyLength, int StoredLength, int ValueLength, int Flags, long Sequence);
    private sealed record EncodedValue(byte[] Bytes, int DecodedLength, int Flags);

    public BinaryProductStore(string path, long diskBudgetBytes, int queueCapacity = 32)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (diskBudgetBytes < HeaderSize + 2 * (RecordHeaderSize + 1 + 32)) throw new ArgumentOutOfRangeException(nameof(diskBudgetBytes));
        if (queueCapacity <= 0) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        this.path = Path.GetFullPath(path);
        string ownerPath = OperatingSystem.IsWindows() ? this.path.ToUpperInvariant() : this.path;
        stagingOwner = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(ownerPath));
        this.queueCapacity = queueCapacity;
        this.diskBudgetBytes = diskBudgetBytes;
        queue = Channel.CreateBounded<Action>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });
        worker = Task.Run(ProcessAsync);
    }

    public bool TryGet(byte[] key, out Task<byte[]?> result)
    {
        ArgumentNullException.ThrowIfNull(key);
        var completion = NewCompletion<byte[]?>();
        result = completion.Task;
        if (disposed) { completion.TrySetResult(null); return false; }
        if (key.Length == 0 || key.Length > MaxKeyLength)
        {
            Interlocked.Increment(ref rejected);
            completion.TrySetResult(null);
            return false;
        }
        byte[] copy = (byte[])key.Clone();
        int lane = LaneOf(copy);
        Interlocked.Increment(ref pendingOperations);
        bool submitted = Submit(completion, () =>
        {
            try
            {
                if (unusable) { Interlocked.Increment(ref laneMisses[lane]); Interlocked.Increment(ref misses); return null; }
                EnsureOpen();
                if (entries.TryGetValue(Convert.ToHexString(copy), out var entry))
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    byte[]? value = ReadEntryValue(entry);
                    sw.Stop();
                    Interlocked.Increment(ref readOperations);
                    Interlocked.Add(ref readTicks, sw.ElapsedTicks);
                    if (value == null)
                    {
                        entries.Remove(Convert.ToHexString(copy));
                        Interlocked.Add(ref residentMetadataBytes, -(48 + entry.Key.Length));
                        Interlocked.Increment(ref corruptions);
                        Interlocked.Increment(ref laneMisses[lane]);
                        Interlocked.Increment(ref misses);
                        return null;
                    }
                    Interlocked.Add(ref readBytes, value.Length);
                    Interlocked.Increment(ref laneHits[lane]);
                    Interlocked.Increment(ref hits);
                    return value;
                }
                Interlocked.Increment(ref laneMisses[lane]);
                Interlocked.Increment(ref misses);
                return null;
            }
            finally { Interlocked.Decrement(ref pendingOperations); }
        });
        if (!submitted) Interlocked.Decrement(ref pendingOperations);
        return submitted;
    }

    /// <summary>
    /// Queues a write. A false completion after a commit-slot I/O error is
    /// indeterminate: reopening may recover either valid checkpoint. The current
    /// instance fails closed after such an error.
    /// </summary>
    public bool TryPut(byte[] key, byte[] value, out Task<bool> result)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        var completion = NewCompletion<bool>();
        result = completion.Task;
        if (disposed) { completion.TrySetResult(false); return false; }
        if (key.Length == 0 || key.Length > MaxKeyLength || value.Length > MaxValueLength)
        {
            Interlocked.Increment(ref rejected);
            completion.TrySetResult(false);
            return false;
        }
        long bytes = key.Length + value.Length + RecordHeaderSize + 32;
        if (!ReservePending(bytes)) { Interlocked.Increment(ref rejected); completion.TrySetResult(false); return false; }
        byte[] keyCopy = (byte[])key.Clone();
        byte[] valueCopy = (byte[])value.Clone();
        Interlocked.Increment(ref pendingOperations);
        bool submitted = Submit(completion, () =>
        {
            try
            {
                if (unusable) return false;
                EnsureOpen();
                if (unusable) return false;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Put(keyCopy, valueCopy);
                sw.Stop();
                Interlocked.Increment(ref writes);
                Interlocked.Increment(ref writeOperations);
                Interlocked.Add(ref writeTicks, sw.ElapsedTicks);
                Interlocked.Add(ref writeBytes, keyCopy.Length + valueCopy.Length);
                return true;
            }
            catch
            {
                // A failed staging write is not a checkpoint. Do not permit
                // further writes if its space cannot be reclaimed.
                try { CleanupStaging(); }
                catch { unusable = true; }
                return false;
            }
            finally
            {
                Interlocked.Decrement(ref pendingOperations);
                ReleasePending(bytes);
            }
        });
        if (!submitted)
        {
            Interlocked.Decrement(ref pendingOperations);
            ReleasePending(bytes);
        }
        return submitted;
    }

    public bool TryClear(out Task<bool> result)
    {
        var completion = NewCompletion<bool>();
        result = completion.Task;
        if (disposed) { completion.TrySetResult(false); return false; }
        Interlocked.Increment(ref pendingOperations);
        bool submitted = Submit(completion, () =>
        {
            try
            {
                if (unusable) return false;
                EnsureOpen();
                if (unusable) return false;
                try { Clear(); }
                catch
                {
                    try { CleanupStaging(); } catch { unusable = true; }
                    throw;
                }
                return true;
            }
            finally { Interlocked.Decrement(ref pendingOperations); }
        });
        if (!submitted) Interlocked.Decrement(ref pendingOperations);
        return submitted;
    }

    /// <summary>Returns queue admission only, not resize success. Use TrySetDiskBudget and await its result to observe completion.</summary>
    public bool SetDiskBudget(long newBudget) => TrySetDiskBudget(newBudget, out _);

    /// <summary>Queues a resize; completion is false if safe compaction cannot fit within the new budget.</summary>
    public bool TrySetDiskBudget(long newBudget, out Task<bool> result)
    {
        var completion = NewCompletion<bool>();
        result = completion.Task;
        if (newBudget < HeaderSize + 2 * (RecordHeaderSize + 1 + 32) || disposed)
        {
            completion.TrySetResult(false);
            return false;
        }
        return Submit(completion, () =>
        {
            try
            {
                if (unusable) return false;
                EnsureOpen();
                if (unusable) return false;
                if (file!.Length > newBudget / 2)
                    Compact(null, null, 0, newBudget / 2, newBudget);
                Volatile.Write(ref diskBudgetBytes, newBudget);
                return true;
            }
            catch
            {
                try { CleanupStaging(); } catch { unusable = true; }
                return false;
            }
        });
    }

    /// <summary>
    /// Queues an explicit durable checkpoint. Every write is already a durable commit; this only
    /// reclaims space left by overwritten records when the live generation is at most two thirds of
    /// the file. Completion is false only when the store is unusable or compaction fails.
    /// </summary>
    public bool TryCheckpoint(out Task<bool> result)
    {
        var completion = NewCompletion<bool>();
        result = completion.Task;
        if (disposed)
        {
            completion.TrySetResult(false);
            return false;
        }
        return Submit(completion, () =>
        {
            try
            {
                if (unusable) return false;
                EnsureOpen();
                if (unusable) return false;
                long live = HeaderSize;
                foreach (var entry in entries.Values)
                    live += RecordSize(entry.KeyLength, entry.StoredLength);
                if (file!.Length <= live + live / 2)
                    return true;
                Compact(null, null, 0, Volatile.Read(ref diskBudgetBytes) / 2);
                return true;
            }
            catch
            {
                try { CleanupStaging(); } catch { unusable = true; }
                return false;
            }
        });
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

    private bool Submit<T>(TaskCompletionSource<T> completion, Func<T> action)
    {
        bool ok = queue.Writer.TryWrite(() =>
        {
            try
            {
                completion.TrySetResult(action());
            }
            catch (Exception ex)
            {
                try { file?.Dispose(); } catch { }
                file = null;
                entries.Clear();
                unusable = true;
                completion.TrySetException(ex);
            }
        });
        if (!ok) { Interlocked.Increment(ref rejected); completion.TrySetResult(default!); }
        else Interlocked.Increment(ref accepted);
        return ok;
    }

    private async Task ProcessAsync()
    {
        try { await foreach (Action a in queue.Reader.ReadAllAsync()) a(); }
        finally { try { file?.Dispose(); } catch { } }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        queue.Writer.TryComplete();
        await worker.ConfigureAwait(false);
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

    private void EnsureOpen()
    {
        if (file != null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Interlocked.Exchange(ref diskUsageBytes, file.Length);
        try
        {
            CleanupStaging();
        }
        catch
        {
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }
        entries.Clear();
        Interlocked.Exchange(ref residentMetadataBytes, 0);
        sequence = 0;
        unusable = false;
        end = HeaderSize;
        commitSerial = 0;
        commitSlot = 0;
        if (file.Length == 0)
        {
            WriteHeaderEmpty();
            return;
        }
        byte[] mg = new byte[8];
        file.Position = 0;
        if (file.Read(mg, 0, 8) == 8 &&
            (mg.AsSpan().SequenceEqual(LegacyMagic) ||
             mg.AsSpan().SequenceEqual(FifthMagic) ||
             mg.AsSpan().SequenceEqual(PreviousMagic) ||
             mg.AsSpan().SequenceEqual(SeventhMagic) ||
             mg.AsSpan().SequenceEqual(EighthMagic)))
        {
            ReplaceWithEmpty();
            return;
        }
        file.Position = 0;
        byte[] header = new byte[HeaderSize];
        if (file.Read(header, 0, header.Length) != header.Length)
        {
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }
        if (!header.AsSpan(0, 8).SequenceEqual(Magic))
        {
            // Unknown (including newer) version: leave the file untouched and
            // fail closed rather than risking an incompatible rewrite.
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }
        // Recover the highest valid slot. A damaged latest slot rolls back to
        // the previous checkpoint, which may return an older product for the
        // same key. Callers must include every dependency and product version in
        // immutable content-addressed keys. The damaged write is not durable.
        long bestSerial = 0; long bestEnd = 0; int bestSlot = 0;
        for (int i = 0; i < 2; i++)
        {
            var slot = header.AsSpan(SlotOffset + i * SlotSize, SlotSize);
            long serial = BinaryPrimitives.ReadInt64LittleEndian(slot[..8]);
            long committedEnd = BinaryPrimitives.ReadInt64LittleEndian(slot.Slice(8, 8));
            byte[] digest = slot.Slice(16, 32).ToArray();
            byte[] input = new byte[8 + 8 + 8];
            Magic.CopyTo(input, 0);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8, 8), serial);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16, 8), committedEnd);
            if (serial > bestSerial && committedEnd >= HeaderSize && committedEnd <= file.Length &&
                digest.SequenceEqual(SHA256.HashData(input)))
            {
                bestSerial = serial; bestEnd = committedEnd; bestSlot = i;
            }
        }
        if (bestSerial == 0)
        {
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }
        commitSerial = bestSerial;
        commitSlot = bestSlot;
        if (!ScanCommitted(bestEnd))
        {
            // A damaged committed record may have replaced an earlier value. Do not
            // expose any earlier entry when the remaining committed log is unknown.
            unusable = true;
            Interlocked.Increment(ref corruptions);
            return;
        }
        file.Position = end;
    }

    private void LoadIndex()
    {
        entries.Clear();
        Interlocked.Exchange(ref residentMetadataBytes, 0);
        sequence = 0;
        end = HeaderSize;
        if (file == null) { FailReload(); return; }
        byte[] header = new byte[HeaderSize];
        file.Position = 0;
        if (file.Read(header, 0, header.Length) != header.Length ||
            !header.AsSpan(0, 8).SequenceEqual(Magic)) { FailReload(); return; }
        long bestSerial = 0, bestEnd = 0;
        int bestSlot = 0;
        for (int i = 0; i < 2; i++)
        {
            var slot = header.AsSpan(SlotOffset + i * SlotSize, SlotSize);
            long serial = BinaryPrimitives.ReadInt64LittleEndian(slot[..8]);
            long committedEnd = BinaryPrimitives.ReadInt64LittleEndian(slot.Slice(8, 8));
            byte[] digest = slot.Slice(16, 32).ToArray();
            byte[] input = new byte[24];
            Magic.CopyTo(input, 0);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8, 8), serial);
            BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16, 8), committedEnd);
            if (serial > bestSerial && committedEnd >= HeaderSize && committedEnd <= file.Length &&
                digest.SequenceEqual(SHA256.HashData(input)))
            {
                bestSerial = serial; bestEnd = committedEnd; bestSlot = i;
            }
        }
        if (bestSerial == 0) { FailReload(); return; }
        commitSerial = bestSerial;
        commitSlot = bestSlot;
        if (!ScanCommitted(bestEnd))
        {
            FailReload();
        }
        file.Position = end;
    }

    private void FailReload()
    {
        entries.Clear();
        Interlocked.Exchange(ref residentMetadataBytes, 0);
        unusable = true;
        Interlocked.Increment(ref corruptions);
        throw new IOException("Replacement cache checkpoint is invalid.");
    }

    /// <summary>
    /// Rebuilds the in-memory index from committed framing. Only record headers
    /// and keys are read; values are never loaded here. The key hash binds the
    /// index to the key so a damaged committed replacement cannot be mistaken
    /// for the older value it superseded.
    /// </summary>
    private bool ScanCommitted(long committedEnd)
    {
        entries.Clear();
        Interlocked.Exchange(ref residentMetadataBytes, 0);
        sequence = 0;
        end = HeaderSize;
        long pos = HeaderSize;
        while (pos < committedEnd)
        {
            if (pos + RecordHeaderSize > committedEnd) return FailScan();
            file!.Position = pos;
            byte[] rh = new byte[RecordHeaderSize];
            if (file.Read(rh, 0, rh.Length) != rh.Length) return FailScan();
            if (!SHA256.HashData(rh.AsSpan(0, FramingSize)).AsSpan().SequenceEqual(rh.AsSpan(FramingSize, DigestSize)))
                return FailScan();
            uint kl = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(0, 4));
            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(4, 4));
            uint decoded = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(8, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(12, 4));
            if (kl == 0 || kl > MaxKeyLength || stored > MaxValueLength || decoded > MaxValueLength ||
                flags > 1 || (flags == 0 && stored != decoded)) return FailScan();
            long recordSize = RecordHeaderSize + (long)kl + stored + DigestSize;
            if (pos + recordSize > committedEnd) return FailScan();
            byte[] key = new byte[kl];
            file.Position = pos + RecordHeaderSize;
            if (file.Read(key, 0, key.Length) != key.Length) return FailScan();
            if (!SHA256.HashData(key).AsSpan().SequenceEqual(rh.AsSpan(KeyHashOffset, KeyHashSize)))
                return FailScan();
            string id = Convert.ToHexString(key);
            if (entries.TryGetValue(id, out var old)) Interlocked.Add(ref residentMetadataBytes, -(48 + old.Key.Length));
            entries[id] = new IndexEntry(key, pos, (int)kl, (int)stored, (int)decoded, (int)flags, ++sequence);
            Interlocked.Add(ref residentMetadataBytes, 48 + key.Length);
            pos += recordSize;
        }
        if (pos != committedEnd) return FailScan();
        end = committedEnd;
        return true;
    }

    private bool FailScan()
    {
        entries.Clear();
        Interlocked.Exchange(ref residentMetadataBytes, 0);
        sequence = 0;
        return false;
    }

    /// <summary>
    /// Atomically replaces a known-incompatible disposable cache file with an
    /// empty LRPROD09 generation. If replacement cannot be completed safely the
    /// old file is left untouched and the store fails closed.
    /// </summary>
    private void ReplaceWithEmpty()
    {
        string temp = path + ".tmp";
        try
        {
            if (file!.Length + HeaderSize > DiskBudgetBytes)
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
            try { file?.Dispose(); } finally { file = null; }
            File.Move(temp, path, overwrite: true);
            file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Interlocked.Exchange(ref diskUsageBytes, file.Length);
            entries.Clear();
            Interlocked.Exchange(ref residentMetadataBytes, 0);
            sequence = 0;
            end = HeaderSize;
            commitSerial = 1;
            commitSlot = 0;
            unusable = false;
        }
        catch
        {
            try { CleanupStaging(); } catch { }
            try { file ??= new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
            catch { file = null; }
            unusable = true;
            Interlocked.Increment(ref corruptions);
        }
    }

    private void WriteHeaderEmpty()
    {
        byte[] header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        // slot 0 serial 1 committedEnd HeaderSize
        byte[] slot = MakeSlot(1, HeaderSize);
        slot.CopyTo(header, SlotOffset);
        file!.Position = 0;
        file.Write(header, 0, header.Length);
        file.SetLength(HeaderSize);
        file.Flush(true);
        Interlocked.Exchange(ref diskUsageBytes, file.Length);
        end = HeaderSize;
        commitSerial = 1;
        commitSlot = 0;
    }

    private static byte[] MakeSlot(long serial, long committedEnd)
    {
        byte[] slot = new byte[SlotSize];
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(0, 8), serial);
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(8, 8), committedEnd);
        byte[] input = new byte[8 + 8 + 8];
        Magic.CopyTo(input, 0);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(8, 8), serial);
        BinaryPrimitives.WriteInt64LittleEndian(input.AsSpan(16, 8), committedEnd);
        SHA256.HashData(input).CopyTo(slot, 16);
        return slot;
    }

    private byte[]? ReadEntryValue(IndexEntry entry) => ReadEntryValue(entry, out _);

    private byte[]? ReadEntryValue(IndexEntry entry, out byte[]? verifiedDigest)
    {
        verifiedDigest = null;
        try
        {
            file!.Position = entry.Offset;
            byte[] rh = new byte[RecordHeaderSize];
            file.ReadExactly(rh);
            if (!SHA256.HashData(rh.AsSpan(0, FramingSize)).AsSpan().SequenceEqual(rh.AsSpan(FramingSize, DigestSize)))
                return null;
            uint kl = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(0, 4));
            uint stored = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(4, 4));
            uint decoded = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(8, 4));
            uint flags = BinaryPrimitives.ReadUInt32LittleEndian(rh.AsSpan(12, 4));
            if (kl == 0 || kl != entry.KeyLength || stored != entry.StoredLength ||
                decoded != entry.ValueLength || flags != entry.Flags) return null;
            byte[] key = new byte[kl];
            file.ReadExactly(key);
            if (!key.AsSpan().SequenceEqual(entry.Key) ||
                !SHA256.HashData(key).AsSpan().SequenceEqual(rh.AsSpan(KeyHashOffset, KeyHashSize)))
                return null;
            byte[] value = new byte[stored];
            file.ReadExactly(value);
            byte[] hash = new byte[DigestSize];
            file.ReadExactly(hash);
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
        catch (EndOfStreamException) { throw; }
    }

    private void Put(byte[] key, byte[] value)
    {
        int lane = LaneOf(key);
        EncodedValue encoded = EncodeValue(value);
        long recSize = RecordSize(key.Length, encoded.Bytes.Length);
        long usable = Volatile.Read(ref diskBudgetBytes) / 2;
        if (end + recSize > usable)
        {
            Compact(key, encoded, recSize, usable);
            return;
        }
        long off = end;
        long next = end;
        WriteRecord(file!, key, encoded, ref next);
        file!.Flush(true);
        Interlocked.Exchange(ref diskUsageBytes, file.Length);
        InjectFault("before-commit-slot");
        long newSerial = commitSerial + 1;
        int newSlot = 1 - commitSlot;
        try
        {
            file.Position = SlotOffset + newSlot * SlotSize;
            file.Write(MakeSlot(newSerial, next), 0, SlotSize);
            InjectFault("after-commit-slot-write");
            file.Flush(true);
        }
        catch
        {
            // The slot may have reached disk despite an error. Do not publish
            // another commit until the store is reopened and recovery chooses it.
            unusable = true;
            throw;
        }
        end = next;
        commitSerial = newSerial;
        commitSlot = newSlot;
        string id = Convert.ToHexString(key);
        if (entries.TryGetValue(id, out var old)) Interlocked.Add(ref residentMetadataBytes, -(48 + old.Key.Length));
        entries[id] = new IndexEntry((byte[])key.Clone(), off, key.Length, encoded.Bytes.Length,
            value.Length, encoded.Flags, ++sequence);
        Interlocked.Add(ref residentMetadataBytes, 48 + key.Length);
        Interlocked.Increment(ref laneWrites[lane]);
    }

    private void Compact(byte[]? newKey, EncodedValue? newValue, long newRecSize, long usable, long? budget = null)
    {
        if (HeaderSize + newRecSize > usable)
            throw new IOException("Record exceeds the usable cache budget.");
        // select survivors
        var candidates = entries.Values.OrderByDescending(e => e.Sequence).ToList();
        var selected = new List<IndexEntry>();
        long used = HeaderSize + newRecSize;
        foreach (var e in candidates)
        {
            long sz = RecordSize(e.KeyLength, e.StoredLength);
            if (used + sz > usable) continue;
            selected.Add(e);
            used += sz;
        }
        // ensure old+new temp within budget
        long oldLength = file!.Length;
        long estTemp = used;
        if (oldLength + estTemp > (budget ?? Volatile.Read(ref diskBudgetBytes)))
            throw new IOException("budget too small for compaction");
        string temp = path + ".tmp";
        using (var tf = CreateStaging())
        {
            byte[] header = new byte[HeaderSize];
            Magic.CopyTo(header, 0);
            StagingMarker.CopyTo(header, 8);
            stagingOwner.CopyTo(header, 24);
            tf.Write(header, 0, header.Length);
            long pos = HeaderSize;
            var ordered = selected.OrderBy(e => e.Sequence).ToList();
            foreach (var e in ordered)
            {
                InjectFault("before-compaction-read");
                var v = ReadEntryValue(e, out var verifiedDigest);
                if (v == null)
                {
                    Interlocked.Increment(ref corruptions);
                    continue;
                }
                InjectFault("before-compaction-copy");
                CopyVerifiedRecord(tf, e, verifiedDigest!, ref pos);
            }
            if (newKey != null)
            {
                WriteRecord(tf, newKey, newValue!, ref pos);
                Interlocked.Increment(ref laneWrites[LaneOf(newKey)]);
            }
            // rewrite header slots
            tf.Position = 0;
            tf.Write(Magic, 0, Magic.Length);
            byte[] hdr = new byte[HeaderSize];
            Magic.CopyTo(hdr, 0);
            StagingMarker.CopyTo(hdr, 8);
            stagingOwner.CopyTo(hdr, 24);
            MakeSlot(1, pos).CopyTo(hdr, SlotOffset);
            tf.Position = 0;
            tf.Write(hdr, 0, HeaderSize);
            tf.Flush(true);
            tf.SetLength(pos);
        }
        file.Dispose();
        file = null;
        try
        {
            InjectFault("before-compaction-move");
            File.Move(temp, path, true);
        }
        finally
        {
            try
            {
                file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Interlocked.Exchange(ref diskUsageBytes, file.Length);
                InjectFault("before-replacement-reload");
                LoadIndex();
            }
            catch
            {
                file?.Dispose();
                file = null;
                unusable = true;
                throw;
            }
            finally
            {
                // Failed moves leave only an uncommitted staging file.
                try { CleanupStaging(); }
                catch { unusable = true; }
            }
        }
        Interlocked.Increment(ref evictions);
    }

    private static long RecordSize(int keyLength, int valueLength) =>
        RecordHeaderSize + (long)keyLength + valueLength + DigestSize;

    private void CopyVerifiedRecord(Stream destination, IndexEntry entry, byte[] verifiedDigest, ref long pos)
    {
        file!.Position = entry.Offset;
        byte[] header = new byte[RecordHeaderSize];
        file.ReadExactly(header);
        byte[] key = new byte[entry.KeyLength];
        file.ReadExactly(key);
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
        while (remaining > 0)
        {
            int count = Math.Min(remaining, buffer.Length);
            file.ReadExactly(buffer.AsSpan(0, count));
            hash.AppendData(buffer.AsSpan(0, count));
            destination.Write(buffer, 0, count);
            remaining -= count;
            InjectFault("during-compaction-copy");
        }
        byte[] digest = new byte[DigestSize];
        file.ReadExactly(digest);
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

    private void Clear()
    {
        string temp = path + ".tmp";
        if (file!.Length + HeaderSize > Volatile.Read(ref diskBudgetBytes))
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
        file.Dispose();
        file = null;
        try
        {
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            // Reopen either the original or the atomically installed empty generation.
            file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Interlocked.Exchange(ref diskUsageBytes, file.Length);
            LoadIndex();
        }
    }

    private long EstimateMetadataBytes() => Interlocked.Read(ref residentMetadataBytes);
}
