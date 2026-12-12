#if PERSISTENCE_TESTS
using System.Reflection;
using LunarRay.Persistence;

namespace LunarRay.Meshing.Tests;

[TestClass]
public class PersistenceStoreTests
{
    private const int HeaderSize = 160;
    private const int RecordHeaderSize = 80;
    private const int KeyHashOffset = 8;
    private const int DigestSize = 32;
    private const int SlotOffset = 64;
    private const int SlotSize = 48;

    private static byte[] Bytes(string text) => System.Text.Encoding.UTF8.GetBytes(text);

    [TestMethod]
    public async Task CorruptLatestSlotRollsBackReplacementToPreviousCheckpoint()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryPut(Bytes("immutable-key"), Bytes("old"), out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("immutable-key"), Bytes("new"), out var second));
                Assert.IsTrue(await second);
            }
            byte[] bytes = File.ReadAllBytes(path);
            bytes[SlotOffset + 16] ^= 0x80; // second put published slot zero
            File.WriteAllBytes(path, bytes);
            await using (var reopened = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(reopened.TryGet(Bytes("immutable-key"), out var read));
                CollectionAssert.AreEqual(Bytes("old"), await read);
            }
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task MidCopyIoFailurePreservesOriginalCheckpoint()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        byte[] original = Noise(20000);
        try
        {
            await using (var store = new BinaryProductStore(path, 100000))
            {
                for (int i = 0; i < 2; i++)
                {
                    Assert.IsTrue(store.TryPut(Bytes("old"), original, out var put));
                    Assert.IsTrue(await put);
                }
            }
            byte[] before = File.ReadAllBytes(path);
            await using (var store = new BinaryProductStore(path, 100000))
            {
                store.FaultInjection = boundary =>
                {
                    if (boundary == "during-compaction-copy") throw new IOException("injected during copy");
                };
                Assert.IsTrue(store.TryPut(Bytes("new"), Noise(12000), out var failed));
                Assert.IsFalse(await failed);
                store.FaultInjection = null;
                Assert.IsTrue(store.TryGet(Bytes("old"), out var read));
                CollectionAssert.AreEqual(original, await read);
                Assert.IsTrue(store.TryGet(Bytes("new"), out var missing));
                Assert.IsNull(await missing);
                Assert.IsFalse(File.Exists(path + ".tmp"));
            }
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            await using var reopened = new BinaryProductStore(path, 100000);
            Assert.IsTrue(reopened.TryGet(Bytes("old"), out var recovered));
            CollectionAssert.AreEqual(original, await recovered);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    [DataRow("LRPROD07", "LR-STAGE-07-V001")]
    [DataRow("LRPROD08", "LR-STAGE-08-V001")]
    public async Task OwnedPreviousVersionStagingIsCleaned(string magic, string marker)
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var put));
                Assert.IsTrue(await put);
            }
            byte[] before = File.ReadAllBytes(path);
            byte[] staging = new byte[160];
            Bytes(magic).CopyTo(staging, 0);
            Bytes(marker).CopyTo(staging, 8);
            string owner = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows()) owner = owner.ToUpperInvariant();
            System.Security.Cryptography.SHA256.HashData(Bytes(owner)).CopyTo(staging, 24);
            File.WriteAllBytes(path + ".tmp", staging);
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                CollectionAssert.AreEqual(Bytes("one"), await read);
            }
            Assert.IsFalse(File.Exists(path + ".tmp"));
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CorruptIntermediateStoredLengthCannotExposeOldReplacement()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1024 * 1024))
            {
                foreach (var item in new[] { ("k", Bytes("old")), ("x", new byte[4096]), ("k", Bytes("new")) })
                {
                    Assert.IsTrue(store.TryPut(Bytes(item.Item1), item.Item2, out var put));
                    Assert.IsTrue(await put);
                }
            }
            byte[] bytes = File.ReadAllBytes(path);
            int x = HeaderSize + RecordSize(1, 3);
            int stored = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(x + 4, 4));
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(x + 4, 4), stored + RecordSize(1, 3));
            File.WriteAllBytes(path, bytes);
            await using var reopened = new BinaryProductStore(path, 1024 * 1024);
            Assert.IsTrue(reopened.TryGet(Bytes("k"), out var read));
            Assert.IsNull(await read);
            Assert.IsTrue(reopened.Metrics.Corruptions > 0);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CompactionRejectsBytesChangedAfterInitialValidation()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using var store = new BinaryProductStore(path, 1200);
            Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var first));
            Assert.IsTrue(await first);
            Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var second));
            Assert.IsTrue(await second);
            store.FaultInjection = boundary =>
            {
                if (boundary != "before-compaction-copy") return;
                var field = typeof(BinaryProductStore).GetField("file", BindingFlags.NonPublic | BindingFlags.Instance)!;
                var stream = (FileStream)field.GetValue(store)!;
                stream.Position = HeaderSize + RecordSize(3, 100) + RecordHeaderSize + 3;
                int value = stream.ReadByte();
                stream.Position--;
                stream.WriteByte((byte)(value ^ 0x80));
                long record = HeaderSize + RecordSize(3, 100);
                stream.Position = record;
                byte[] frame = new byte[RecordHeaderSize + 3 + 100];
                stream.ReadExactly(frame);
                stream.Write(System.Security.Cryptography.SHA256.HashData(frame));
                stream.Flush(true);
            };
            Assert.IsTrue(store.TryPut(Bytes("new"), new byte[20], out var put));
            Assert.IsFalse(await put);
            store.FaultInjection = null;
            Assert.IsFalse(File.Exists(path + ".tmp"));
            Assert.IsTrue(store.Metrics.Corruptions > 0);
            Assert.IsTrue(store.TryGet(Bytes("new"), out var missing));
            Assert.IsNull(await missing);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
    private static byte[] Noise(int length)
    {
        byte[] value = new byte[length];
        new Random(12345).NextBytes(value);
        return value;
    }

    [TestMethod]
    public async Task CompressionAndRawFramesRoundTrip()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        byte[] repetitive = new byte[65536];
        byte[] noise = Noise(65536);
        try
        {
            await using (var store = new BinaryProductStore(path, 1024 * 1024))
            {
                Assert.IsTrue(store.TryPut(Bytes("compressed"), repetitive, out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("raw"), noise, out var second));
                Assert.IsTrue(await second);
            }
            byte[] bytes = File.ReadAllBytes(path);
            Assert.AreEqual("LRPROD09", System.Text.Encoding.ASCII.GetString(bytes, 0, 8));
            int stored = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(HeaderSize + 4, 4));
            int flags = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(HeaderSize + 12, 4));
            Assert.AreEqual(1, flags);
            Assert.IsTrue(stored < repetitive.Length / 2);
            int rawOffset = HeaderSize + RecordSize("compressed".Length, stored);
            Assert.AreEqual(0, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(rawOffset + 12, 4)));
            Assert.AreEqual(noise.Length, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(rawOffset + 4, 4)));
            await using var reopened = new BinaryProductStore(path, 1024 * 1024);
            Assert.IsTrue(reopened.TryGet(Bytes("compressed"), out var compressed));
            CollectionAssert.AreEqual(repetitive, await compressed);
            Assert.IsTrue(reopened.TryGet(Bytes("raw"), out var raw));
            CollectionAssert.AreEqual(noise, await raw);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CompactionRetainsCompressedSurvivor()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryPut(Bytes("compressed"), new byte[4096], out var first));
                Assert.IsTrue(await first);
                for (int i = 0; i < 6; i++)
                {
                    Assert.IsTrue(store.TryPut(Bytes("filler"), Noise(500), out var put));
                    Assert.IsTrue(await put);
                }
                Assert.IsTrue(store.Metrics.Evictions > 0);
                Assert.IsTrue(store.TryGet(Bytes("compressed"), out var read));
                CollectionAssert.AreEqual(new byte[4096], await read);
            }
            await using var reopened = new BinaryProductStore(path, 4096);
            Assert.IsTrue(reopened.TryGet(Bytes("compressed"), out var recovered));
            CollectionAssert.AreEqual(new byte[4096], await recovered);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompressedCorruptionAndOversizedOutputAreRejected(bool forgedDecodedLength)
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1024 * 1024))
            {
                Assert.IsTrue(store.TryPut(Bytes("key"), new byte[65536], out var put));
                Assert.IsTrue(await put);
            }
            byte[] bytes = File.ReadAllBytes(path);
            int stored = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(HeaderSize + 4, 4));
            int dataOffset = HeaderSize + RecordHeaderSize + 3;
            if (forgedDecodedLength)
            {
                // A valid checksum must not make a decompressor expand past its declared length.
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(HeaderSize + 8, 4), 1);
                System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(HeaderSize, 48)).CopyTo(bytes, HeaderSize + 48);
                byte[] hash = System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(HeaderSize, RecordHeaderSize + 3 + stored));
                hash.CopyTo(bytes, dataOffset + stored);
            }
            else bytes[dataOffset] ^= 0x80;
            File.WriteAllBytes(path, bytes);
            await using var reopened = new BinaryProductStore(path, 1024 * 1024);
            Assert.IsTrue(reopened.TryGet(Bytes("key"), out var read));
            Assert.IsNull(await read);
            Assert.IsTrue(reopened.Metrics.Corruptions > 0);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task MalformedDeflateWithMatchingRecordDigestIsRejected()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1024 * 1024))
            {
                Assert.IsTrue(store.TryPut(Bytes("key"), new byte[65536], out var put));
                Assert.IsTrue(await put);
            }
            byte[] bytes = File.ReadAllBytes(path);
            int stored = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(HeaderSize + 4, 4));
            int dataOffset = HeaderSize + RecordHeaderSize + 3;
            bytes[dataOffset] = 0xff;
            byte[] hash = System.Security.Cryptography.SHA256.HashData(bytes.AsSpan(HeaderSize, RecordHeaderSize + 3 + stored));
            hash.CopyTo(bytes, dataOffset + stored);
            File.WriteAllBytes(path, bytes);
            await using var reopened = new BinaryProductStore(path, 1024 * 1024);
            Assert.IsTrue(reopened.TryGet(Bytes("key"), out var read));
            Assert.IsNull(await read);
            Assert.IsTrue(reopened.Metrics.Corruptions > 0);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task AggregatePendingWritesRespectByteLimit()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            await using var store = new BinaryProductStore(path, 128L * 1024 * 1024);
            store.FaultInjection = boundary =>
            {
                if (boundary == "before-commit-slot")
                {
                    blocked.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
                }
            };
            byte[] value = new byte[12 * 1024 * 1024];
            Assert.IsTrue(store.TryPut(Bytes("a"), value, out var first));
            try
            {
                Assert.IsTrue(blocked.Wait(TimeSpan.FromSeconds(30)), "Worker did not reach the checkpoint boundary.");
                Assert.IsTrue(store.TryPut(Bytes("b"), value, out var second));
                Assert.IsFalse(store.TryPut(Bytes("c"), value, out var third));
                Assert.IsFalse(await third);
                Assert.IsTrue(store.PendingBytes <= 32L * 1024 * 1024);
                Assert.AreEqual(1L, store.Metrics.Rejected);
                release.Set();
                Assert.IsTrue(await first);
                Assert.IsTrue(await second);
                Assert.AreEqual(0L, store.PendingBytes);
            }
            finally { release.Set(); }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task AdjacentStoreNamedLikeStagingIsPreserved()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        string other = path + ".tmp";
        try
        {
            await using (var b = new BinaryProductStore(other, 4096))
            {
                Assert.IsTrue(b.TryClear(out var clear));
                Assert.IsTrue(await clear);
                Assert.IsTrue(b.TryPut(Bytes("b"), Bytes("value"), out var put));
                Assert.IsTrue(await put);
            }
            byte[] before = File.ReadAllBytes(other);
            await using (var a = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(a.TryPut(Bytes("a"), Bytes("value"), out var put));
                Assert.IsFalse(await put);
            }
            CollectionAssert.AreEqual(before, File.ReadAllBytes(other));
            await using var reopened = new BinaryProductStore(other, 4096);
            Assert.IsTrue(reopened.TryGet(Bytes("b"), out var read));
            CollectionAssert.AreEqual(Bytes("value"), await read);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task InvalidReplacementReloadFailsClosed(bool shortHeader)
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using var store = new BinaryProductStore(path, 1024);
            Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var first));
            Assert.IsTrue(await first);
            store.FaultInjection = boundary =>
            {
                if (boundary != "before-replacement-reload") return;
                var field = typeof(BinaryProductStore).GetField("file",
                    BindingFlags.NonPublic | BindingFlags.Instance)!;
                var stream = (FileStream)field.GetValue(store)!;
                if (shortHeader) stream.SetLength(20);
                else
                {
                    stream.Position = SlotOffset;
                    stream.Write(new byte[2 * SlotSize]);
                }
                stream.Flush(true);
            };
            Assert.IsTrue(store.TryPut(Bytes("new"), new byte[110], out var failed));
            Assert.IsFalse(await failed);
            store.FaultInjection = null;
            Assert.IsTrue(store.TryPut(Bytes("later"), Bytes("bad"), out var later));
            Assert.IsFalse(await later);
            Assert.IsTrue(store.TryGet(Bytes("old"), out var read));
            Assert.IsNull(await read);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task StagingWriteFailureCleansOwnedFileAndPreservesRecord()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1024))
            {
                Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var first));
                Assert.IsTrue(await first);
                store.FaultInjection = boundary =>
                {
                    if (boundary == "after-staging-created") throw new IOException("injected");
                };
                Assert.IsTrue(store.TryPut(Bytes("new"), new byte[110], out var failed));
                Assert.IsFalse(await failed);
                store.FaultInjection = null;
                Assert.IsFalse(File.Exists(path + ".tmp"));
                Assert.IsTrue(store.TryGet(Bytes("old"), out var read));
                Assert.AreEqual(100, (await read)!.Length);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CompactionPeakFitsCombinedBudget()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using var store = new BinaryProductStore(path, 1024);
            Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var first));
            Assert.IsTrue(await first);
            long peak = 0;
            store.FaultInjection = boundary =>
            {
                if (boundary == "before-compaction-move")
                    peak = new FileInfo(path).Length + new FileInfo(path + ".tmp").Length;
            };
            Assert.IsTrue(store.TryPut(Bytes("new"), new byte[110], out var next));
            Assert.IsTrue(await next);
            Assert.IsTrue(peak > 0);
            Assert.IsTrue(peak <= 1024);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task OversizedRecordDoesNotReplaceCommittedGeneration()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1024))
            {
                Assert.IsTrue(store.TryPut(Bytes("old"), Bytes("value"), out var first));
                Assert.IsTrue(await first);
                long before = new FileInfo(path).Length;
                Assert.IsTrue(store.TryPut(Bytes("large"), Noise(500), out var put));
                Assert.IsFalse(await put);
                Assert.AreEqual(before, new FileInfo(path).Length);
                Assert.IsFalse(File.Exists(path + ".tmp"));
                Assert.IsTrue(store.TryGet(Bytes("old"), out var read));
                CollectionAssert.AreEqual(Bytes("value"), await read);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompactionReadIoFailurePreservesPreviousGeneration(bool unexpectedEof)
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1240))
            {
                Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var replacement));
                Assert.IsTrue(await replacement);
                store.FaultInjection = boundary =>
                {
                    if (boundary == "before-compaction-read")
                        throw unexpectedEof ? new EndOfStreamException("injected") : new IOException("injected");
                };
                Assert.IsTrue(store.TryPut(Bytes("new"), new byte[20], out var put));
                Assert.IsFalse(await put);
                store.FaultInjection = null;
                Assert.IsFalse(File.Exists(path + ".tmp"));
                Assert.IsTrue(store.TryGet(Bytes("old"), out var read));
                Assert.AreEqual(100, (await read)!.Length);
                Assert.IsTrue(store.TryGet(Bytes("new"), out var missing));
                Assert.IsNull(await missing);
            }
            await using var reopened = new BinaryProductStore(path, 1240);
            Assert.IsTrue(reopened.TryGet(Bytes("old"), out var recovered));
            Assert.AreEqual(100, (await recovered)!.Length);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task PrePublicationFailureDoesNotCommitFailedRecord()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryPut(Bytes("old"), Bytes("one"), out var first));
                Assert.IsTrue(await first);
                store.FaultInjection = boundary =>
                {
                    if (boundary == "before-commit-slot") throw new IOException("injected");
                };
                Assert.IsTrue(store.TryPut(Bytes("failed"), Bytes("bad"), out var failed));
                Assert.IsFalse(await failed);
                store.FaultInjection = null;
                Assert.IsTrue(store.TryPut(Bytes("next"), Bytes("two"), out var next));
                Assert.IsTrue(await next);
                Assert.IsTrue(store.TryGet(Bytes("failed"), out var missing));
                Assert.IsNull(await missing);
            }
            await using var reopened = new BinaryProductStore(path, 4096);
            Assert.IsTrue(reopened.TryGet(Bytes("old"), out var old));
            CollectionAssert.AreEqual(Bytes("one"), await old);
            Assert.IsTrue(reopened.TryGet(Bytes("failed"), out var absent));
            Assert.IsNull(await absent);
            Assert.IsTrue(reopened.TryGet(Bytes("next"), out var present));
            CollectionAssert.AreEqual(Bytes("two"), await present);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task SlotWriteFailureFailsClosedUntilReopened()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryPut(Bytes("old"), Bytes("one"), out var first));
                Assert.IsTrue(await first);
                store.FaultInjection = boundary =>
                {
                    if (boundary == "after-commit-slot-write") throw new IOException("injected");
                };
                Assert.IsTrue(store.TryPut(Bytes("new"), Bytes("two"), out var failed));
                Assert.IsFalse(await failed);
                store.FaultInjection = null;
                Assert.IsTrue(store.TryGet(Bytes("old"), out var closed));
                Assert.IsNull(await closed);
                Assert.IsTrue(store.TryPut(Bytes("later"), Bytes("bad"), out var later));
                Assert.IsFalse(await later);
            }
            await using var reopened = new BinaryProductStore(path, 4096);
            Assert.IsTrue(reopened.TryGet(Bytes("old"), out var old));
            CollectionAssert.AreEqual(Bytes("one"), await old);
            Assert.IsTrue(reopened.TryGet(Bytes("new"), out var read));
            var value = await read;
            if (value != null) CollectionAssert.AreEqual(Bytes("two"), value);
            Assert.IsTrue(reopened.TryGet(Bytes("later"), out var absent));
            Assert.IsNull(await absent);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CompactionMoveFailureReopensPriorGeneration()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1024))
            {
                Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var first));
                Assert.IsTrue(await first);
                store.FaultInjection = boundary =>
                {
                    if (boundary == "before-compaction-move") throw new IOException("injected");
                };
                Assert.IsTrue(store.TryPut(Bytes("failed"), new byte[100], out var failed));
                Assert.IsFalse(await failed);
                store.FaultInjection = null;
                Assert.IsTrue(store.TryGet(Bytes("old"), out var old));
                Assert.AreEqual(100, (await old)!.Length);
                Assert.IsTrue(store.TryGet(Bytes("failed"), out var missing));
                Assert.IsNull(await missing);
                Assert.IsTrue(store.TryPut(Bytes("next"), new byte[100], out var next));
                Assert.IsTrue(await next);
            }
            await using var reopened = new BinaryProductStore(path, 1024);
            Assert.IsTrue(reopened.TryGet(Bytes("failed"), out var absent));
            Assert.IsNull(await absent);
            Assert.IsTrue(reopened.TryGet(Bytes("next"), out var present));
            Assert.AreEqual(100, (await present)!.Length);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task OversizedReadKeyIsRejectedBeforeQueueing()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using var store = new BinaryProductStore(path, 4096);
            Assert.IsFalse(store.TryGet(new byte[1025], out var read));
            Assert.IsNull(await read);
            Assert.AreEqual(0, store.PendingOperations);
            Assert.IsFalse(File.Exists(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task ResizeReportsWhenCrashSafeShrinkCannotFit()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using var store = new BinaryProductStore(path, 4096);
            Assert.IsTrue(store.TryPut(Bytes("a"), Noise(300), out var put));
            Assert.IsTrue(await put);
            Assert.IsTrue(store.TrySetDiskBudget(400, out var failed));
            Assert.IsFalse(await failed);
            Assert.AreEqual(4096L, store.DiskBudgetBytes);
            Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
            Assert.AreEqual(300, (await read)!.Length);
            Assert.IsTrue(store.TrySetDiskBudget(1000, out var resized));
            Assert.IsTrue(await resized);
            Assert.AreEqual(1000L, store.DiskBudgetBytes);
            Assert.IsTrue(new FileInfo(path).Length <= 500);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    private static int RecordSize(int keyLength, int valueLength) =>
        RecordHeaderSize + keyLength + valueLength + DigestSize;

    private static long DigestOffset(long recordOffset, int keyLength, int valueLength) =>
        recordOffset + RecordHeaderSize + keyLength + valueLength;

    [TestMethod]
    public async Task FirstWriteDoesNotModifyUnknownFormat()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        Directory.CreateDirectory(dir);
        byte[] original = new byte[HeaderSize];
        Bytes("LRPROD99").CopyTo(original, 0);
        File.WriteAllBytes(path, original);
        try
        {
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("value"), out var put));
                Assert.IsFalse(await put);
            }
            CollectionAssert.AreEqual(original, File.ReadAllBytes(path));
        }
        finally { Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task ExplicitCheckpointReclaimsOverwrittenRecords()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 64000))
            {
                byte[] value = Noise(3000);
                for (int i = 0; i < 8; i++)
                {
                    Assert.IsTrue(store.TryPut(Bytes("key"), value, out var put));
                    Assert.IsTrue(await put);
                }
                long before = new FileInfo(path).Length;
                Assert.IsTrue(store.TryCheckpoint(out var checkpoint));
                Assert.IsTrue(await checkpoint);
                long after = new FileInfo(path).Length;
                Assert.IsTrue(after < before / 2, $"Compaction should reclaim overwritten records ({before} -> {after}).");
                Assert.IsTrue(store.TryGet(Bytes("key"), out var read));
                CollectionAssert.AreEqual(value, await read);
                Assert.IsFalse(File.Exists(path + ".tmp"));
            }
            await using var reopened = new BinaryProductStore(path, 64000);
            Assert.IsTrue(reopened.TryGet(Bytes("key"), out var recovered));
            Assert.AreEqual(3000, (await recovered)!.Length);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task RoundTripClearAndBudget()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1024))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var put));
                Assert.IsTrue(await put);
                Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                CollectionAssert.AreEqual(Bytes("one"), await read);
                Assert.IsTrue(store.TryClear(out var clear));
                Assert.IsTrue(await clear);
                Assert.IsTrue(store.TryGet(Bytes("a"), out read));
                Assert.IsNull(await read);
                for (int i = 0; i < 30; i++)
                {
                    Assert.IsTrue(store.TryPut(Bytes(i.ToString()), new byte[50], out put));
                    Assert.IsTrue(await put);
                }
                Assert.IsTrue(store.Metrics.Evictions > 0);
            }
            Assert.IsTrue(new FileInfo(path).Length <= 1024);
            await using (var store = new BinaryProductStore(path, 1024))
            {
                Assert.IsTrue(store.TryGet(Bytes("29"), out var read));
                Assert.AreEqual(50, (await read)!.Length);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CorruptRecordIsMissAndBudgetChangePreservesFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("b"), Bytes("two"), out var second));
                Assert.IsTrue(await second);
            }
            byte[] bytes = File.ReadAllBytes(path);
            // Records begin at 160. "a"/"one" is 44 bytes; damage the second
            // record's digest only. The committed framing stays intact.
            long secondRecordOffset = HeaderSize + RecordSize(1, 3);
            bytes[DigestOffset(secondRecordOffset, 1, 3)] ^= 0x80;
            File.WriteAllBytes(path, bytes);
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var first));
                CollectionAssert.AreEqual(Bytes("one"), await first);
                Assert.IsTrue(store.TryGet(Bytes("b"), out var secondRead));
                Assert.IsNull(await secondRead);
                Assert.IsTrue(store.Metrics.Corruptions > 0);
            }
            byte[] before = File.ReadAllBytes(path);
            await using (var store = new BinaryProductStore(path, 1024))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                CollectionAssert.AreEqual(Bytes("one"), await read);
            }
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task OnlyCommitSlotCorruptionMakesStoreUnusableWithoutModifyingFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            var store = new BinaryProductStore(path, 1024);
            Assert.IsTrue(store.TryPut(Bytes("old"), Bytes("value"), out var put));
            await store.DisposeAsync();
            Assert.IsTrue(await put);

            await using (var cleared = new BinaryProductStore(path, 1024))
            {
                Assert.IsTrue(cleared.TryClear(out var clear));
                Assert.IsTrue(await clear);
            }
            byte[] bytes = File.ReadAllBytes(path);
            // Clear leaves exactly one commit slot (slot zero) at offset 64.
            bytes[SlotOffset + 16] ^= 0x80; // slot zero digest
            File.WriteAllBytes(path, bytes);

            await using (var reopened = new BinaryProductStore(path, 1024))
            {
                Assert.IsTrue(reopened.TryGet(Bytes("old"), out var read));
                Assert.IsNull(await read);
                Assert.IsTrue(reopened.Metrics.Corruptions > 0);
                Assert.IsTrue(reopened.TryPut(Bytes("x"), Bytes("y"), out var rejected));
                Assert.IsFalse(await rejected);
            }
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CorruptRecordDoesNotHideSiblingRecords()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                foreach (string key in new[] { "a", "b", "c" })
                {
                    Assert.IsTrue(store.TryPut(Bytes(key), Bytes("v"), out var put));
                    Assert.IsTrue(await put);
                }
            }
            byte[] bytes = File.ReadAllBytes(path);
            long second = HeaderSize + RecordSize(1, 1);
            bytes[DigestOffset(second, 1, 1)] ^= 0x80;
            File.WriteAllBytes(path, bytes);
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var a));
                CollectionAssert.AreEqual(Bytes("v"), await a);
                Assert.IsTrue(store.TryGet(Bytes("b"), out var b));
                Assert.IsNull(await b);
                Assert.IsTrue(store.TryGet(Bytes("c"), out var c));
                CollectionAssert.AreEqual(Bytes("v"), await c);
                Assert.IsTrue(store.TryPut(Bytes("d"), Bytes("v"), out var put));
                Assert.IsTrue(await put);
                Assert.IsTrue(store.TryGet(Bytes("d"), out var d));
                CollectionAssert.AreEqual(Bytes("v"), await d);
                Assert.IsTrue(store.Metrics.Corruptions > 0);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CorruptReplacementDoesNotExposeOlderValue()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("old"), out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("new"), out var second));
                Assert.IsTrue(await second);
            }
            byte[] bytes = File.ReadAllBytes(path);
            long secondRecord = HeaderSize + RecordSize(3, 3);
            bytes[DigestOffset(secondRecord, 3, 3)] ^= 0x80;
            File.WriteAllBytes(path, bytes);
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("key"), out var read));
                Assert.IsNull(await read); // never fall back to "old"
                Assert.IsTrue(store.Metrics.Corruptions > 0);
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("other"), out var put));
                Assert.IsTrue(await put);
                Assert.IsTrue(store.TryGet(Bytes("key"), out var after));
                CollectionAssert.AreEqual(Bytes("other"), await after);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task ZeroedCommittedRecordHeaderFailsClosed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("old"), out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("new"), out var second));
                Assert.IsTrue(await second);
            }
            byte[] bytes = File.ReadAllBytes(path);
            // Zero the second record's 40-byte framing header. Record boundaries
            // can no longer be trusted, so the store must fail closed.
            long secondRecord = HeaderSize + RecordSize(3, 3);
            Array.Clear(bytes, (int)secondRecord, RecordHeaderSize);
            File.WriteAllBytes(path, bytes);
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("key"), out var read));
                Assert.IsNull(await read); // never expose the older "old" value
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("retry"), out var put));
                Assert.IsFalse(await put);
                Assert.IsTrue(store.Metrics.Corruptions > 0);
            }
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CorruptCommittedReplacementKeyFailsClosedAndHidesOlderValue()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("old"), out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("new"), out var second));
                Assert.IsTrue(await second);
            }
            byte[] bytes = File.ReadAllBytes(path);
            long secondRecord = HeaderSize + RecordSize(3, 3);
            // Flip a byte inside the committed replacement's key. The key hash
            // no longer matches, so the committed scan must fail closed rather
            // than resolving the key to the older value.
            bytes[secondRecord + RecordHeaderSize + 1] ^= 0x80;
            File.WriteAllBytes(path, bytes);
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("key"), out var read));
                Assert.IsNull(await read); // never expose the older "old" value
                Assert.IsTrue(store.TryPut(Bytes("key"), Bytes("retry"), out var put));
                Assert.IsFalse(await put);
                Assert.IsTrue(store.Metrics.Corruptions > 0);
            }
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task TornLatestEndSlotRecoversPreviousCommit()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("b"), Bytes("two"), out var second));
                Assert.IsTrue(await second);
            }
            byte[] bytes = File.ReadAllBytes(path);
            // The second put published slot zero (offset 64).
            bytes[SlotOffset + 16] ^= 0x80;
            File.WriteAllBytes(path, bytes);
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var first));
                CollectionAssert.AreEqual(Bytes("one"), await first);
                Assert.IsTrue(store.TryGet(Bytes("b"), out var second));
                Assert.IsNull(await second);
            }
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CorruptLatestSlotFallsBackWithoutChangingFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 4096))
            {
                for (int i = 0; i < 5; i++)
                {
                    Assert.IsTrue(store.TryPut(Bytes(i.ToString()), new byte[150], out var put));
                    Assert.IsTrue(await put);
                }
            }
            byte[] bytes = File.ReadAllBytes(path);
            // Five puts alternate slots; the fifth publishes slot one at 112.
            bytes[112 + 16] ^= 0x80; // slot one digest
            File.WriteAllBytes(path, bytes);
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryGet(Bytes("0"), out var prior));
                Assert.IsNotNull(await prior);
                Assert.IsTrue(store.TryGet(Bytes("4"), out var newest));
                Assert.IsNull(await newest);
            }
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task InterruptedAppendIsIgnoredAndOverwritten()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var put));
                Assert.IsTrue(await put);
            }
            // Bytes written after the committed end without a slot update are a
            // torn append: they must be ignored, not surfaced.
            byte[] junk = new byte[100];
            Array.Fill(junk, (byte)0x5A);
            using (var appended = new FileStream(path, FileMode.Append, FileAccess.Write))
                appended.Write(junk, 0, junk.Length);

            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                CollectionAssert.AreEqual(Bytes("one"), await read);
                Assert.IsTrue(store.TryPut(Bytes("b"), Bytes("two"), out var put));
                Assert.IsTrue(await put);
                Assert.IsTrue(store.TryGet(Bytes("b"), out var b));
                CollectionAssert.AreEqual(Bytes("two"), await b);
                Assert.IsTrue(store.TryGet(Bytes("a"), out var a));
                CollectionAssert.AreEqual(Bytes("one"), await a);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task TruncatedCommittedTailFallsBackToPreviousSlot()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var first));
                Assert.IsTrue(await first);
                Assert.IsTrue(store.TryPut(Bytes("b"), Bytes("two"), out var second));
                Assert.IsTrue(await second);
            }
            byte[] bytes = File.ReadAllBytes(path);
            long secondRecord = HeaderSize + RecordSize(1, 3);
            long truncated = secondRecord + RecordHeaderSize + 1 + 2; // inside record b
            File.WriteAllBytes(path, bytes[..(int)truncated]);

            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var first));
                CollectionAssert.AreEqual(Bytes("one"), await first);
                Assert.IsTrue(store.TryGet(Bytes("b"), out var second));
                Assert.IsNull(await second);
            }
            Assert.AreEqual(truncated, new FileInfo(path).Length);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task StartupKeepsOnlyIndexMetadataAndReadsPayloadsLazily()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1 << 20))
            {
                for (int i = 0; i < 20; i++)
                {
                    Assert.IsTrue(store.TryPut(Bytes("k" + i), Noise(512), out var put));
                    Assert.IsTrue(await put);
                }
            }
            long fileLength = new FileInfo(path).Length;
            Assert.IsTrue(fileLength > 10_000);

            await using (var store = new BinaryProductStore(path, 1 << 20))
            {
                // Open without touching any stored payload.
                Assert.IsTrue(store.TryGet(Bytes("absent"), out var absent));
                Assert.IsNull(await absent);
                Assert.IsTrue(store.ResidentMetadataBytes > 0);
                Assert.IsTrue(store.ResidentMetadataBytes < 5_000); // ~1 KB of keys/offsets
                Assert.IsTrue(store.ResidentMetadataBytes < fileLength / 2);

                Assert.IsTrue(store.TryGet(Bytes("k0"), out var read));
                Assert.AreEqual(512, (await read)!.Length);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task PostOpenPayloadCorruptionIsDetectedOnRead()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var put));
                Assert.IsTrue(await put);
                Assert.IsTrue(store.TryGet(Bytes("a"), out var first));
                CollectionAssert.AreEqual(Bytes("one"), await first);

                // The store is already open and indexed. Flip a payload byte
                // through its own stream to emulate disk bit rot after startup.
                var field = typeof(BinaryProductStore).GetField("file",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                var stream = (FileStream)field!.GetValue(store)!;
                long valueOffset = HeaderSize + RecordHeaderSize + 1; // skip key "a"
                stream.Position = valueOffset;
                int original = stream.ReadByte();
                Assert.IsTrue(original >= 0);
                stream.Position = valueOffset;
                stream.WriteByte((byte)(original ^ 0x80));
                stream.Flush(true);

                Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                Assert.IsNull(await read);
                Assert.IsTrue(store.Metrics.Corruptions > 0);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task NoPreallocationWritesOnlyRecordBytes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 1 << 20))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), new byte[10], out var put));
                Assert.IsTrue(await put);
                Assert.AreEqual(HeaderSize + RecordSize(1, 10), new FileInfo(path).Length);
            }
            for (int i = 0; i < 100; i++)
            {
                await using var store = new BinaryProductStore(path, 1 << 20);
                Assert.IsTrue(store.TryPut(Bytes("k"), new byte[10], out var put));
                Assert.IsTrue(await put);
            }
            Assert.IsTrue(new FileInfo(path).Length < 64 * 1024);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task BudgetResizePreservesProductsAndFile()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        byte[] payload = Noise(300);
        try
        {
            await using (var store = new BinaryProductStore(path, 1 << 20))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), payload, out var put));
                Assert.IsTrue(await put);
            }
            long length = new FileInfo(path).Length;
            await using (var shrunk = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(shrunk.TryGet(Bytes("a"), out var read));
                CollectionAssert.AreEqual(payload, await read);
                Assert.AreEqual(length, new FileInfo(path).Length);
                Assert.IsTrue(shrunk.TrySetDiskBudget(8192, out var resize));
                Assert.IsTrue(await resize);
                Assert.AreEqual(8192, shrunk.DiskBudgetBytes);
            }
            await using (var tiny = new BinaryProductStore(path, 400))
            {
                // A budget below the current length must not truncate or hide
                // committed products; shrinking is deferred.
                Assert.IsTrue(length > 400);
                Assert.IsTrue(tiny.TryGet(Bytes("a"), out var read));
                CollectionAssert.AreEqual(payload, await read);
                Assert.AreEqual(length, new FileInfo(path).Length);
                Assert.IsTrue(tiny.IsOverBudget);
                Assert.IsTrue(tiny.TrySetDiskBudget(400, out var resize));
                Assert.IsFalse(await resize);
                Assert.IsTrue(tiny.IsOverBudget);
            }
            await using (var grown = new BinaryProductStore(path, 1 << 20))
            {
                Assert.IsTrue(grown.TryGet(Bytes("a"), out var read));
                CollectionAssert.AreEqual(payload, await read);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task EmptyKeyIsRejectedWithoutTouchingDisk()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using var store = new BinaryProductStore(path, 2048);
            Assert.IsFalse(store.TryPut(Array.Empty<byte>(), Bytes("value"), out var put));
            Assert.IsFalse(await put);
            Assert.IsTrue(store.Metrics.Rejected > 0);
            Assert.AreEqual(0L, store.PendingBytes);
            Assert.AreEqual(0, store.PendingOperations);
            Assert.IsFalse(File.Exists(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task OversizedRecordIsRejectedByThePerRecordCap()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using var store = new BinaryProductStore(path, 128L * 1024 * 1024);
            // 33 MiB exceeds the 16 MiB per-record limit, so the submission is rejected before it
            // can ever reach the queue. Aggregate pending-byte capping is covered by
            // AggregatePendingWritesRespectByteLimit.
            byte[] tooLarge = new byte[33 * 1024 * 1024];
            Assert.IsFalse(store.TryPut(Bytes("big"), tooLarge, out var rejected));
            Assert.IsFalse(await rejected);
            Assert.AreEqual(0L, store.PendingBytes);
            Assert.AreEqual(0, store.PendingOperations);
            Assert.IsTrue(store.Metrics.Rejected > 0);

            Assert.IsTrue(store.TryPut(Bytes("small"), new byte[16], out var put));
            Assert.IsTrue(await put);
            Assert.AreEqual(0L, store.PendingBytes);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task FallbackPutReleasesItsReservationBeforeTheNextPutFinishes()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        var seedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var compactionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseSeed = new ManualResetEventSlim();
        using var releaseCompaction = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        try
        {
            await using var store = new BinaryProductStore(path, 1024, faultInjection: boundary =>
            {
                if (boundary == "before-commit-slot" && seedStarted.TrySetResult())
                {
                    if (!releaseSeed.Wait(timeout)) throw new TimeoutException();
                }
                if (boundary == "before-compaction-move")
                {
                    compactionStarted.TrySetResult();
                    if (!releaseCompaction.Wait(timeout)) throw new TimeoutException();
                }
            });

            Task<bool> second;
            try
            {
                Assert.IsTrue(store.TryPut(Bytes("s"), [1], out var seed));
                await seedStarted.Task.WaitAsync(timeout);
                // Together these do not fit in the current generation. The first can append
                // individually; the second must compact.
                Assert.IsTrue(store.TryPut(Bytes("a"), new byte[8], out var first));
                Assert.IsTrue(store.TryPut(Bytes("b"), new byte[8], out second));
                releaseSeed.Set();
                Assert.IsTrue(await seed.WaitAsync(timeout));
                await compactionStarted.Task.WaitAsync(timeout);
                Assert.IsTrue(await first.WaitAsync(timeout));
                Assert.AreEqual(1, store.PendingOperations);
                Assert.AreEqual((long)RecordSize(1, 8), store.PendingBytes);
            }
            finally
            {
                releaseSeed.Set();
                releaseCompaction.Set();
            }
            Assert.IsTrue(await second.WaitAsync(timeout));
            Assert.AreEqual(0L, store.PendingBytes);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CompactionIsAtomicAndBounded()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 4096))
            {
                for (int i = 0; i < 60; i++)
                {
                    Assert.IsTrue(store.TryPut(Bytes("k" + i), new byte[100], out var put));
                    Assert.IsTrue(await put);
                }
                Assert.IsTrue(store.Metrics.Evictions > 0);
                Assert.IsTrue(new FileInfo(path).Length <= 4096);
                Assert.IsFalse(File.Exists(path + ".tmp"));
            }
            await using (var store = new BinaryProductStore(path, 4096))
            {
                Assert.IsTrue(store.TryGet(Bytes("k59"), out var read));
                Assert.AreEqual(100, (await read)!.Length);
            }
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task KnownOldCacheFormatsAreReplacedAtomically()
    {
        foreach (string magic in new[] { "LRPROD03", "LRPROD05", "LRPROD06", "LRPROD07", "LRPROD08" })
        {
            string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
            string path = Path.Combine(dir, "products.bin");
            try
            {
                Directory.CreateDirectory(dir);
                byte[] old = new byte[600];
                Bytes(magic).CopyTo(old, 0);
                File.WriteAllBytes(path, old);

                await using (var store = new BinaryProductStore(path, 2048))
                {
                    Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var put));
                    Assert.IsTrue(await put);
                    Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                    CollectionAssert.AreEqual(Bytes("one"), await read);
                }
                byte[] replaced = File.ReadAllBytes(path);
                CollectionAssert.AreEqual(Bytes("LRPROD09"), replaced[..8]);
                Assert.IsFalse(File.Exists(path + ".tmp"));
            }
            finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
        }
    }

    [TestMethod]
    public async Task UnknownNewerCacheFormatIsLeftUntouchedAndFailsClosed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            Directory.CreateDirectory(dir);
            byte[] newer = new byte[600];
            Bytes("LRPROD99").CopyTo(newer, 0);
            File.WriteAllBytes(path, newer);
            byte[] before = File.ReadAllBytes(path);

            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                Assert.IsNull(await read);
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var put));
                Assert.IsFalse(await put);
                long corruptions = store.Metrics.Corruptions;
                Assert.IsTrue(corruptions > 0);
                Assert.IsTrue(store.TryCheckpoint(out var checkpoint));
                Assert.IsFalse(await checkpoint);
                Assert.IsTrue(store.TrySetDiskBudget(4096, out var resize));
                Assert.IsFalse(await resize);
                Assert.IsTrue(store.TryClear(out var clear));
                Assert.IsFalse(await clear);
                Assert.AreEqual(corruptions, store.Metrics.Corruptions);
            }
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task CheckpointRetriesTransientOpenFailure()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            Directory.CreateDirectory(path);
            await using var store = new BinaryProductStore(path, 2048);
            await store.Initialization;
            Assert.IsFalse(store.IsReady);
            Assert.AreEqual(0L, store.Metrics.Corruptions);

            Directory.Delete(path);
            Assert.IsTrue(store.TryCheckpoint(out var checkpoint));
            Assert.IsTrue(await checkpoint);
            Assert.IsTrue(store.IsReady);
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task InterruptedLegacyReplacementFailsClosedWithoutTruncation()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            Directory.CreateDirectory(dir);
            byte[] old = new byte[600];
            Bytes("LRPROD06").CopyTo(old, 0);
            File.WriteAllBytes(path, old);
            // No staging file exists; the replacement is interrupted right after its staging file
            // is created, so ReplaceWithEmpty must discard the staging and leave the legacy file
            // untouched. The fault is seeded through the constructor because initialization runs on
            // a background task and a late property assignment would race it.
            await using (var store = new BinaryProductStore(path, 2048, faultInjection: boundary =>
            {
                if (boundary == "after-staging-created") throw new IOException("injected");
            }))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                Assert.IsNull(await read);
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var put));
                Assert.IsFalse(await put);
                Assert.IsFalse(store.IsReady);
                Assert.IsTrue(store.Metrics.Corruptions > 0);
            }
            CollectionAssert.AreEqual(old, File.ReadAllBytes(path));
            Assert.IsFalse(File.Exists(path + ".tmp"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task InterruptedCompactionTempFileDoesNotAffectOpen()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("one"), out var put));
                Assert.IsTrue(await put);
            }
            byte[] before = File.ReadAllBytes(path);
            byte[] staging = new byte[160];
            Bytes("LRPROD09").CopyTo(staging, 0);
            Bytes("LR-STAGE-09-V001").CopyTo(staging, 8);
            string owner = Path.GetFullPath(path);
            if (OperatingSystem.IsWindows()) owner = owner.ToUpperInvariant();
            System.Security.Cryptography.SHA256.HashData(Bytes(owner)).CopyTo(staging, 24);
            File.WriteAllBytes(path + ".tmp", staging);

            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryGet(Bytes("a"), out var read));
                CollectionAssert.AreEqual(Bytes("one"), await read);
            }
            CollectionAssert.AreEqual(before, File.ReadAllBytes(path));
            Assert.IsFalse(File.Exists(path + ".tmp"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task FailedReplacementReloadReleasesItsHandlesForReopen()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        BinaryProductStore? store = null;
        try
        {
            store = new BinaryProductStore(path, 1024, faultInjection: boundary =>
            {
                if (boundary != "before-replacement-reload") return;
                var field = typeof(BinaryProductStore).GetField("file",
                    BindingFlags.NonPublic | BindingFlags.Instance)!;
                var stream = (FileStream)field.GetValue(store!)!;
                stream.SetLength(20);
                stream.Flush(true);
            });

            Assert.IsTrue(store.TryPut(Bytes("old"), new byte[100], out var first));
            Assert.IsTrue(await first);
            Assert.IsTrue(store.TryPut(Bytes("new"), new byte[110], out var failed));
            Assert.IsFalse(await failed, "A replacement that fails to reload must fail closed.");
            await store.DisposeAsync();
            store = null;

            // A leaked replacement handle would keep the file locked or make disposal reopen hang;
            // the recovered store must open and fail closed cleanly instead.
            await using var reopened = new BinaryProductStore(path, 4096);
            Assert.IsTrue(reopened.TryGet(Bytes("old"), out var read));
            Assert.IsNull(await read, "A cache whose replacement failed to reload must not serve products.");
            await reopened.Initialization;
            Assert.IsTrue(reopened.Metrics.Corruptions > 0, "The reopen must report the invalid generation.");
            Assert.IsFalse(reopened.IsReady, "An invalid generation must not advertise itself as ready.");
        }
        finally
        {
            if (store is not null) await store.DisposeAsync();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [TestMethod]
    public async Task UnknownStagingFileIsNeverDeletedOrOverwritten()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            Directory.CreateDirectory(dir);
            byte[] unrelated = Bytes("this file is not cache staging");
            File.WriteAllBytes(path + ".tmp", unrelated);
            await using (var store = new BinaryProductStore(path, 2048))
            {
                Assert.IsTrue(store.TryPut(Bytes("a"), Bytes("b"), out var put));
                Assert.IsFalse(await put);
            }
            CollectionAssert.AreEqual(unrelated, File.ReadAllBytes(path + ".tmp"));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task ReadsCompleteWhileAWriteBatchIsBlockedBeforeCommit()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            await using var store = new BinaryProductStore(path, 1 << 20);
            byte[] committed = Bytes("committed-value");
            Assert.IsTrue(store.TryPut(Bytes("stable"), committed, out var seed));
            Assert.IsTrue(await seed);

            store.FaultInjection = boundary =>
            {
                if (boundary != "before-commit-slot") return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
            };
            Assert.IsTrue(store.TryPut(Bytes("queued"), new byte[512], out var blocked));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(30)), "Write lane did not reach the commit boundary.");

            // The read lane must not queue behind the blocked write.
            Assert.IsTrue(store.TryGet(Bytes("stable"), out var read));
            var value = await read.WaitAsync(TimeSpan.FromSeconds(5));
            CollectionAssert.AreEqual(committed, value);

            release.Set();
            Assert.IsTrue(await blocked.WaitAsync(TimeSpan.FromSeconds(30)));
            store.FaultInjection = null;
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task ReadersObserveOnlyThePreviousCheckpointUntilTheBatchCommits()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            await using var store = new BinaryProductStore(path, 1 << 20);
            byte[] first = Bytes("first");
            byte[] second = Bytes("second");
            Assert.IsTrue(store.TryPut(Bytes("key"), first, out var seed));
            Assert.IsTrue(await seed);

            store.FaultInjection = boundary =>
            {
                if (boundary != "before-commit-slot") return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
            };
            Assert.IsTrue(store.TryPut(Bytes("key"), second, out var blocked));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(30)));

            // The replacement is appended but not committed: readers must still see the old value.
            Assert.IsTrue(store.TryGet(Bytes("key"), out var read));
            CollectionAssert.AreEqual(first, await read.WaitAsync(TimeSpan.FromSeconds(5)));

            release.Set();
            Assert.IsTrue(await blocked.WaitAsync(TimeSpan.FromSeconds(30)));
            store.FaultInjection = null;

            Assert.IsTrue(store.TryGet(Bytes("key"), out var after));
            CollectionAssert.AreEqual(second, await after.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task QueuedPutsShareASingleDurableCommitCheckpoint()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            await using var store = new BinaryProductStore(path, 1 << 20);
            store.FaultInjection = boundary =>
            {
                if (boundary != "before-commit-slot") return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
            };
            Assert.IsTrue(store.TryPut(Bytes("seed"), new byte[64], out var seedPut));
            Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(30)), "Write lane did not reach the commit boundary.");

            var queued = new List<Task<bool>>();
            for (int i = 0; i < 8; i++)
            {
                Assert.IsTrue(store.TryPut(Bytes("batch" + i), new byte[64], out var put));
                queued.Add(put);
            }

            release.Set();
            Assert.IsTrue(await seedPut.WaitAsync(TimeSpan.FromSeconds(30)));
            foreach (var put in queued) Assert.IsTrue(await put.WaitAsync(TimeSpan.FromSeconds(30)));
            store.FaultInjection = null;

            var metrics = store.Metrics;
            Assert.AreEqual(9L, metrics.WriteBatchRecords, "Every record must be accounted for.");
            Assert.IsTrue(metrics.WriteBatches <= 2,
                $"Nine writes should share one commit after the blocked seed (batches={metrics.WriteBatches}).");
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task ReadsStayCorrectWhileCompactionReplacesTheGeneration()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        using var stop = new CancellationTokenSource();
        try
        {
            await using var store = new BinaryProductStore(path, 2048);
            byte[] stable = new byte[200];
            new Random(7).NextBytes(stable);
            Assert.IsTrue(store.TryPut(Bytes("stable"), stable, out var seed));
            Assert.IsTrue(await seed);

            var failures = new List<string>();
            int reads = 0;
            int misses = 0;
            var reader = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Assert.IsTrue(store.TryGet(Bytes("stable"), out var read));
                    var value = await read.ConfigureAwait(false);
                    // A miss is a legitimate fallback while the file generation is being replaced
                    // or after eviction; a value, however, must always be the committed one.
                    if (value is null) { Interlocked.Increment(ref misses); continue; }
                    if (!value.AsSpan().SequenceEqual(stable))
                    {
                        lock (failures) failures.Add($"len {value.Length}");
                        return;
                    }
                    Interlocked.Increment(ref reads);
                }
            });

            // Force repeated compaction/generation replacement while the reader is running.
            for (int i = 0; i < 24; i++)
            {
                Assert.IsTrue(store.TryPut(Bytes("k" + i), new byte[200], out var put));
                Assert.IsTrue(await put.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            stop.Cancel();
            await reader.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.IsTrue(store.Metrics.Evictions > 0, "The workload should have compacted at least once.");
            Assert.IsTrue(reads > 0, "The concurrent reader did not complete a read.");
            lock (failures) Assert.AreEqual(0, failures.Count, string.Join(",", failures));

            // A record committed last must be readable and byte-identical after generation churn.
            byte[] tail = new byte[200];
            new Random(9).NextBytes(tail);
            Assert.IsTrue(store.TryPut(Bytes("tail"), tail, out var last));
            Assert.IsTrue(await last.WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.IsTrue(store.TryGet(Bytes("tail"), out var final));
            CollectionAssert.AreEqual(tail, await final.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task DisposeWithOutstandingOperationsCompletesEveryCaller()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            var store = new BinaryProductStore(path, 1 << 20);
            var writes = new List<Task<bool>>();
            for (int i = 0; i < 16; i++)
            {
                Assert.IsTrue(store.TryPut(Bytes("d" + i), new byte[256], out var put));
                writes.Add(put);
            }
            var reads = new List<Task<byte[]?>>();
            for (int i = 0; i < 4; i++)
            {
                Assert.IsTrue(store.TryGet(Bytes("d" + i), out var get));
                reads.Add(get);
            }

            await store.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            foreach (var write in writes) await write.WaitAsync(TimeSpan.FromSeconds(5));
            foreach (var read in reads) await read.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [TestMethod]
    public async Task ClearWithOutstandingReadsLeavesNoStaleValues()
    {
        string dir = Path.Combine(Path.GetTempPath(), "lunar-products-" + Guid.NewGuid());
        string path = Path.Combine(dir, "products.bin");
        try
        {
            await using var store = new BinaryProductStore(path, 1 << 20);
            Assert.IsTrue(store.TryPut(Bytes("k"), Bytes("v"), out var put));
            Assert.IsTrue(await put);
            Assert.IsTrue(store.TryGet(Bytes("k"), out var before));
            CollectionAssert.AreEqual(Bytes("v"), await before.WaitAsync(TimeSpan.FromSeconds(5)));

            var pendingReads = new List<Task<byte[]?>>();
            for (int i = 0; i < 4; i++)
            {
                Assert.IsTrue(store.TryGet(Bytes("k"), out var get));
                pendingReads.Add(get);
            }
            Assert.IsTrue(store.TryClear(out var clear));
            Assert.IsTrue(await clear.WaitAsync(TimeSpan.FromSeconds(15)));
            foreach (var get in pendingReads) await get.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.IsTrue(store.TryGet(Bytes("k"), out var after));
            Assert.IsNull(await after.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
#endif
