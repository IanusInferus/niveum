using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Krustallos;
using Firefly.Streaming;
using Version = Krustallos.Version;

public static partial class Program
{
    private sealed class CaptureLog
    {
        public readonly List<TransactionInfo> Transactions = new List<TransactionInfo>();
        public List<RuntimeTransactionSnapshot> Snapshots { get; } = new List<RuntimeTransactionSnapshot>();
        public void Append(Version Version, ChangeRecord[] Changes, IVersionedPartition[] Partitions)
        {
            var Transaction = new TransactionInfo(Version, Changes);
            var Snapshot = new RuntimeTransactionSnapshot(Version, Partitions);
            Transactions.Add(Transaction);
            Snapshots.Add(Snapshot);
        }
    }

    private static VersionedStore<IImmutableSortedDictionary<string, int>> LoggedStore(string Name)
    {
        return Store(Name);
    }

    private static void Register(ChangeSerializerRegistry Registry, VersionedStore<IImmutableSortedDictionary<string, int>> Store)
    {
        Registry.Register(Store, Value => BitConverter.GetBytes(CounterValue(Value)), (Current, Payload) => CounterState(BitConverter.ToInt32(Payload, 0)));
    }

    private static void Register(ChangeSerializerRegistry Registry, VersionedStore<IImmutableSortedDictionary<int, int>> Store, DictionarySerializer<int, int> Serializer = null)
    {
        Serializer = Serializer ?? DictionaryCodec();
        Registry.Register(Store, Serializer.Encode, Serializer.Decode);
    }

    private static Action[] BinlogTests()
    {
        return new Action[]
        {
            InstancesUseSuppliedSerializerRegistries,
            LoggedInstanceRequiresSerializerRegistry,
            SerializerRegistrationIsConcurrentAndIdempotent,
            SerializerRegistryRejectsAmbiguousPaths,
            InstanceUsesConstructorInjectedLog,
            SnapshotTrackingTransfersCollectedVersions,
            SnapshotTrackingPinsReaderViewLazily,
            SnapshotFilteringIsAllOrNone,
            FailedCommitsAreNotLogged,
            FatalAppendDoesNotRollBackCommittedPartitions,
            DiskFailureIsReportedByWriterThread,
            FatalCallbackCanDisposeBeforeSaving,
            InvalidPartitionMetadataIsReportedByWriterThread,
            CloseDrainsPendingTransactions,
            CleanupContentionDoesNotBlockWriterAllocation,
            ChangedRecordsSurviveRotationsAndDeletes,
            RemovalDoesNotSerializeOrDeserializeRecords,
            UnsupportedFrameFormatIsRejectedForMatchingSnapshot,
            SmallDictionaryChangesDoNotScanValues,
            CountedBytesRoundTrip,
            FireflyStreamsPreserveVersionOneFormat,
            ValidCrcCannotReadBeyondTransactionBody,
            TransactionCrcRejectsEveryTruncatedTail,
            RecoveryUsesNewestMatchingStreamOnly,
            WorkerBranchesAndCreatesFilesLazily,
            FailedCheckpointKeepsOldLog,
            SnapshotIdentityUsesStoredSchemaIdentifier,
            ConcurrentWriterSurvivesRepeatedCheckpointSwitches,
            NoopDictionaryTransactionDoesNotCreateAFile,
            UnsafeLogRangeIsFatal
        };
    }

    private static void InstanceUsesConstructorInjectedLog()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var instance = new Instance(log.Append, serializers);
        var store = LoggedStore("injected");
        Register(serializers, store);
        Write(instance, store);
        Assert(log.Transactions.Count == 1 && BitConverter.ToInt32(log.Transactions[0].Changes[0].Payload, 0) == 1, "Constructor-injected log did not receive committed data");
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            try
            {
                transaction.UpdateVersioned(Store("unregistered"), 0, value => SetCounter(value, CounterValue(value) + 1));
                throw new Exception("Injected log did not require a serializer");
            }
            catch (InvalidOperationException ex)
            {
                Assert(ex.Message.StartsWith("MissingStoreSerializer:", StringComparison.Ordinal), ex.Message);
            }
        }
        var unlogged = new Instance(null, null);
        var plainStore = Store("plain");
        Write(unlogged, plainStore);
        Assert(CounterValue(plainStore.GetPartition(0).GetLastVersionContent()) == 1, "Default instance unexpectedly required logging");
        Assert(typeof(Instance).GetProperty("TransactionLog") == null && typeof(Instance).GetField("TransactionLog") == null, "Transaction log is publicly exposed");
    }

    private static void SnapshotTrackingTransfersCollectedVersions()
    {
        var instance = new Instance(null, null);
        var a = Store("a");
        var b = Store("b");
        Write(instance, a, b);
        using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
        {
            try
            {
                snapshot.EndTrackSnapshotVersions();
                throw new Exception("End without begin accepted");
            }
            catch (InvalidOperationException ex)
            {
                Assert(ex.Message == "SnapshotNotTracked", ex.Message);
            }
            snapshot.BeginTrackSnapshotVersions();
            snapshot.CheckReaderVersioned(a, 0, value => CounterValue(value));
            try
            {
                snapshot.BeginTrackSnapshotVersions();
                throw new Exception("Nested begin accepted");
            }
            catch (InvalidOperationException ex)
            {
                Assert(ex.Message == "SnapshotAlreadyTracked", ex.Message);
            }
            var first = snapshot.EndTrackSnapshotVersions();
            Assert(first.Count == 1 && first.ContainsKey(a.GetPartition(0)), "Collected partition version missing");
            snapshot.CheckReaderVersioned(b, 0, value => CounterValue(value));
            Assert(first.Count == 1, "Reading after end mutated transferred versions");
            snapshot.BeginTrackSnapshotVersions();
            snapshot.CheckReaderVersioned(b, 0, value => CounterValue(value));
            var second = snapshot.EndTrackSnapshotVersions();
            Assert(!ReferenceEquals(first, second) && second.Count == 1 && second.ContainsKey(b.GetPartition(0)), "New tracking scope reused transferred versions");
            first.Clear();
            Assert(second.Count == 1, "Transferred dictionaries share mutable tracking state");
            Write(instance, a, b);
            Assert(snapshot.CheckReaderVersioned(a, 0, value => CounterValue(value)) == 1, "Ending tracking released the pinned reader view");
            try
            {
                snapshot.EndTrackSnapshotVersions();
                throw new Exception("Repeated end accepted");
            }
            catch (InvalidOperationException ex)
            {
                Assert(ex.Message == "SnapshotNotTracked", ex.Message);
            }
        }
        Assert(typeof(Transaction).GetProperty("SnapshotVersions") == null && typeof(Transaction).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public).Length == 0, "Transaction exposes public tracking fields or property");
    }

    private static void SnapshotTrackingPinsReaderViewLazily()
    {
        var instance = new Instance(null, null);
        var a = Store("a");
        var b = Store("b");
        Write(instance, a, b);
        using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
        {
            snapshot.BeginTrackSnapshotVersions();
            Write(instance, a, b);
            Assert(snapshot.CheckReaderVersioned(a, 0, value => CounterValue(value)) == 2, "Tracking eagerly pinned the reader view before the first read");
            Write(instance, a, b);
            Assert(snapshot.CheckReaderVersioned(b, 0, value => CounterValue(value)) == 2, "Later reads did not reuse the lazily pinned view");
            var versions = snapshot.EndTrackSnapshotVersions();
            Assert(versions.Count == 2 && versions[a.GetPartition(0)].Value == versions[b.GetPartition(0)].Value, "Tracked partition versions came from different views");
        }
    }

    private static void SnapshotFilteringIsAllOrNone()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var instance = new Instance(log.Append, serializers);
        var a = LoggedStore("a");
        Register(serializers, a);
        var b = LoggedStore("b");
        Register(serializers, b);
        Write(instance, a, b);
        using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
        {
            snapshot.BeginTrackSnapshotVersions();
            snapshot.CheckReaderVersioned(a, 0, v => CounterValue(v));
            snapshot.CheckReaderVersioned(b, 0, v => CounterValue(v));
            var boundaries = snapshot.EndTrackSnapshotVersions();
            Write(instance, a, b);
            Assert(log.Snapshots[0].IsInSnapshot(boundaries), "Old transaction not included");
            Assert(!log.Snapshots[1].IsInSnapshot(boundaries), "New transaction included");
            var mixed = new Dictionary<IVersionedPartition, Optional<Version>>(boundaries);
            mixed[b.GetPartition(0)] = log.Transactions[1].WriterVersion;
            try
            {
                log.Snapshots[1].IsInSnapshot(mixed);
                throw new Exception("Partial snapshot accepted");
            }
            catch (InvalidOperationException ex)
            {
                Assert(ex.Message == "PartialSnapshotTransaction", ex.Message);
            }
        }
    }

    private static void FailedCommitsAreNotLogged()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var instance = new Instance(log.Append, serializers);
        var s = LoggedStore("s");
        Register(serializers, s);
        using (var t = new Transaction(instance, IsolationLevel.Snapshot))
        {
            var calls = 0;
            t.UpdateVersioned(s, 0, v =>
            {
                calls += 1;
                return calls == 1 ? SetCounter(v, CounterValue(v) + 1) : throw new ApplicationException();
            });
            try
            {
                t.Commit();
                throw new Exception("Expected rollback");
            }
            catch (ApplicationException)
            {

            }
        }
        Assert(log.Transactions.Count == 0, "Rollback was logged");
        Write(instance, s);
        Assert(BitConverter.ToInt32(log.Transactions.Single().Changes.Single().Payload, 0) == 1, "Captured wrong state");
    }

    private static DictionarySerializer<int, int> DictionaryCodec()
    {
        return new DictionarySerializer<int, int>(BitConverter.GetBytes, b => BitConverter.ToInt32(b, 0), v => v / 1000, BitConverter.GetBytes, b => BitConverter.ToInt32(b, 0));
    }

    private static void FatalAppendDoesNotRollBackCommittedPartitions()
    {
        WithDirectory(directory =>
        {
            var a = LoggedStore("a");
            var b = LoggedStore("b");
            var caller = Thread.CurrentThread.ManagedThreadId;
            var fatalThread = 0;
            using (var failed = new ManualResetEventSlim())
            using (var log = new BinaryLogManager(Path.Combine(directory, "fatal.binlog"), Tuple.Create(1UL, 2UL), new Version(Version.WindowSize + 1), ex =>
            {
                fatalThread = Thread.CurrentThread.ManagedThreadId;
                failed.Set();
            }))
            {
                var serializers = new ChangeSerializerRegistry();
                var instance = new Instance(log.Append, serializers);
                Register(serializers, a);
                Register(serializers, b);
                Write(instance, a, b);
                Assert(failed.Wait(TimeSpan.FromSeconds(10)), "Invalid range did not trigger fatal handling");
                Assert(fatalThread != caller, "Fatal handler ran on committing thread");
                using (var reader = new Transaction(instance, IsolationLevel.Snapshot))
                {
                    Assert(reader.CheckReaderVersioned(a, 0, value => CounterValue(value)) == 1 && reader.CheckReaderVersioned(b, 0, value => CounterValue(value)) == 1, "Fatal log error rolled back a committed transaction");
                }
            }
        });
    }

    private static void DiskFailureIsReportedByWriterThread()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "exists.binlog");
            File.WriteAllText(path, "preserved");
            var caller = Thread.CurrentThread.ManagedThreadId;
            var fatalThread = 0;
            var notifications = 0;
            Exception failure = null;
            using (var failed = new ManualResetEventSlim())
            using (var log = new BinaryLogManager(path, Tuple.Create(1UL, 2UL), new Version(0), ex =>
            {
                failure = ex;
                fatalThread = Thread.CurrentThread.ManagedThreadId;
                Interlocked.Increment(ref notifications);
                failed.Set();
            }))
            {
                AppendFrame(log, 1);
                Assert(failed.Wait(TimeSpan.FromSeconds(10)), "Disk failure did not trigger fatal handling");
                Assert(failure is IOException && fatalThread != caller, "Disk failure was not reported by writer thread");
                AppendFrame(log, 2);
            }
            Assert(notifications == 1 && File.ReadAllText(path) == "preserved", "Fatal notification repeated or existing file overwritten");
        });
    }

    private static void FatalCallbackCanDisposeBeforeSaving()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "fatal-disposal.binlog");
            Exception callbackError = null;
            var notifications = 0;
            BinaryLogManager log = null;
            using (var finished = new ManualResetEventSlim())
            {
                log = new BinaryLogManager(path, Tuple.Create(1UL, 2UL), new Version(0), error =>
                {
                    try
                    {
                        notifications += 1;
                        log.Dispose();
                        // Exclusive access proves Dispose closed the active file
                        // before returning to the owner's emergency-save path.
                        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                        {
                            Assert(stream.Length > 28, "Fatal disposal lost written transactions");
                        }

                    }
                    catch (Exception ex)
                    {
                        callbackError = ex;
                    }
                    finally
                    {
                        finished.Set();
                    }
                });
                using (log)
                {
                    AppendFrame(log, 1);
                    log.Append(new Version(2), null, null);
                    Assert(finished.Wait(TimeSpan.FromSeconds(10)), "Fatal callback deadlocked during disposal");
                }
                Assert(callbackError == null, "Fatal callback disposal failed: " + callbackError);
                Assert(notifications == 1 && File.Exists(path), "Fatal disposal repeated notification or deleted recovery data");
            }
        });
    }

    private static void InvalidPartitionMetadataIsReportedByWriterThread()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "invalid-metadata.binlog");
            var caller = Thread.CurrentThread.ManagedThreadId;
            var fatalThread = 0;
            Exception failure = null;
            using (var failed = new ManualResetEventSlim())
            using (var log = new BinaryLogManager(path, Tuple.Create(1UL, 2UL), new Version(0), error =>
            {
                failure = error;
                fatalThread = Thread.CurrentThread.ManagedThreadId;
                failed.Set();
            }))
            {
                var transaction = FrameTransaction();
                log.Append(transaction.WriterVersion, transaction.Changes, null);
                Assert(failed.Wait(TimeSpan.FromSeconds(10)), "Missing partition metadata did not trigger fatal handling");
                Assert(failure is InvalidOperationException && failure.Message == "InvalidTransactionPartitions" && fatalThread != caller, "Partition metadata failure was not reported by the writer thread");
                Assert(!File.Exists(path), "Invalid partition metadata was written to disk");
            }
        });
    }

    private static void CleanupContentionDoesNotBlockWriterAllocation()
    {
        var instance = new Instance(null, null);
        var version = instance.CreateWriterVersion();
        var cleanupGate = typeof(Instance).GetField("ToBeRemovedLockee", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(instance);
        Exception commitError = null;
        var committer = new Thread(() =>
        {
            try
            {
                instance.CommitWriterVersion(version, new HashSet<IVersionedPartition>(), null);
            }
            catch (Exception ex)
            {
                commitError = ex;
            }
        });
        Task<Version> allocation = null;
        try
        {
            lock (cleanupGate)
            {
                committer.Start();
                Assert(SpinWait.SpinUntil(() => (committer.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(10)), "Committer did not wait for cleanup lock");
                allocation = Task.Factory.StartNew(instance.CreateWriterVersion, TaskCreationOptions.LongRunning);
                Assert(allocation.Wait(TimeSpan.FromSeconds(2)), "Cleanup lock contention blocked independent writer allocation");
            }
        }
        finally
        {
            Assert(committer.Join(TimeSpan.FromSeconds(10)), "Committer did not finish after releasing cleanup lock");
            if (allocation != null)
            {
                instance.RevertWriterVersion(allocation.GetAwaiter().GetResult());
            }
        }
        Assert(commitError == null, "Committer failed: " + commitError);
    }

    private static void CloseDrainsPendingTransactions()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "drained.binlog");
            Exception fatal = null;
            using (var log = new BinaryLogManager(path, Tuple.Create(1UL, 2UL), new Version(0), ex => fatal = ex))
            {
                for (var version = 1; version <= 500; version += 1)
                {
                    AppendFrame(log, version);
                }
                log.Close(false); // Close must drain all queued transactions.
            }
            using (var stream = File.OpenRead(path))
            {
                Assert(BinaryLogFormat.ReadHeader(stream.AsReadable(), 1, 2), "Close lost binlog header");
                for (var version = 1; version <= 500; version += 1)
                {
                    bool bad;
                    var transaction = BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad);
                    Assert(transaction != null && !bad && (int)transaction.WriterVersion == version, "Close lost or reordered queued data");
                }
                Assert(stream.Position == stream.Length && fatal == null, "Close caused a fatal error or extra frame");
            }
        });
    }

    private static void ChangedRecordsSurviveRotationsAndDeletes()
    {
        var random = new Random(725);
        IImmutableSortedDictionary<int, int> dictionary = new ImmutableSortedDictionary<int, int>();
        var codec = DictionaryCodec();
        for (var round = 0; round < 1000; round += 1)
        {
            var before = dictionary;
            dictionary = codec.BeginTracking(dictionary);
            for (var n = 0; n < 8; n += 1)
            {
                var key = random.Next(100);
                dictionary = random.Next(4) == 0 ? dictionary.RemoveIfExist(key) : dictionary.AddOrSetItem(key, key * 1000 + random.Next(1000));
            }
            if (round % 71 == 0)
            {
                dictionary = dictionary.RemoveAll();
            }
            var payload = codec.Encode(dictionary);
            dictionary = codec.EndTracking(dictionary);
            var restored = codec.Decode(before, payload);
            Assert(restored.SequenceEqual(dictionary), "Record delta mismatch at " + round);
        }
    }

    private static void RemovalDoesNotSerializeOrDeserializeRecords()
    {
        var before = new ImmutableSortedDictionary<int, byte[]>().Add(1, new byte[1024 * 1024]).Add(2, new byte[]
{
    1
});
        var codec = new DictionarySerializer<int, byte[]>(
            value =>
{
    throw new Exception("Removal serialized a record");
},
            bytes =>
{
    throw new Exception("Removal deserialized a record");
},
            value =>
{
    throw new Exception("Removal reconstructed a key from a record");
},
            BitConverter.GetBytes, bytes => BitConverter.ToInt32(bytes, 0));
        var payload = codec.Encode(codec.BeginTracking(before).Remove(1));
        Assert(payload.Length == 9 && payload[0] == 1 && BitConverter.ToInt32(payload, 1) == 4 && BitConverter.ToInt32(payload, 5) == 1, "Removal did not contain exactly one Int32 key");
        Assert(codec.Decode(before, payload).Single().Key == 2, "Key-only removal replay failed");
    }

    private static void UnsupportedFrameFormatIsRejectedForMatchingSnapshot()
    {
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            BinaryLogFormat.WriteHeader(stream.AsWritable(), 1, 2);
            stream.Position = 8;
            using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
            {
                Assert(reader.ReadInt32() == 1, "Expected initial format version 1");
            }
            stream.Position = 8;
            writer.Write(2);
            stream.Position = 0;
            try
            {
                BinaryLogFormat.ReadHeader(stream.AsReadable(), 1, 2);
                throw new Exception("Unsupported format accepted");
            }
            catch (InvalidDataException)
            {

            }
            stream.Position = 0;
            Assert(!BinaryLogFormat.ReadHeader(stream.AsReadable(), 1, 3), "Unrelated log must not match a different snapshot");
        }
    }

    private static void SmallDictionaryChangesDoNotScanValues()
    {
        var comparisons = 0;
        var dictionary = new ImmutableSortedDictionary<int, int>((a, b) =>
{
    comparisons += 1;
    return a.CompareTo(b);
});
        for (var k = 0; k < 100000; k += 1)
        {
            dictionary = dictionary.Add(k, k);
        }
        comparisons = 0;
        var changed = new TrackingImmutableSortedDictionary<int, int>(dictionary).Remove(49999).Add(100001, 1).SetItem(60000, -1);
        Assert(changed.Changes.Count == 3, "Wrong changed-key count");
        Assert(comparisons < 2000, "Small tracked update scanned the dictionary: " + comparisons);
    }

    private static TransactionInfo FrameTransaction(int Version = 1)
    {
        var path = new string[]
        {
            "s"
        };
        var payload = BitConverter.GetBytes(Version);
        var change = new ChangeRecord(path, 0, 1, payload);
        var changes = new ChangeRecord[]
        {
            change
        };
        var writerVersion = new Version(Version);
        return new TransactionInfo(writerVersion, changes);
    }

    private static void AppendFrame(BinaryLogManager Log, int Version)
    {
        var transaction = FrameTransaction(Version);
        var partition = Store("s").GetPartition(0);
        var partitions = new IVersionedPartition[]
        {
            partition
        };
        Log.Append(transaction.WriterVersion, transaction.Changes, partitions);
    }

    private static byte[] SerializeFramedTransaction(TransactionInfo Transaction)
    {
        var payload = BinaryLogFormat.SerializeTransaction(Transaction);
        using (var stream = Streams.CreateMemoryStream())
        {
            BinaryLogFormat.WriteCountedBytes(stream, payload);
            stream.Position = 0;
            return stream.Read(checked((int)stream.Length));
        }
    }

    private static void CountedBytesRoundTrip()
    {
        var bytes = new byte[]
        {
            1,
            2,
            3
        };
        using (var stream = Streams.CreateMemoryStream())
        {
            BinaryLogFormat.WriteCountedBytes(stream, new byte[0]);
            BinaryLogFormat.WriteCountedBytes(stream, bytes);
            Assert(stream.Length == 11, "Counted bytes must have exactly one Int32 prefix");
            stream.Position = 0;
            var empty = BinaryLogFormat.ReadCountedBytes(stream);
            var restored = BinaryLogFormat.ReadCountedBytes(stream);
            Assert(empty.Length == 0 && restored.SequenceEqual(bytes) && stream.Position == stream.Length, "Counted byte blocks did not round trip");
        }
    }

    private static void FireflyStreamsPreserveVersionOneFormat()
    {
        var frame = SerializeFramedTransaction(FrameTransaction());
        Assert(frame.SequenceEqual(Convert.FromHexString("25000000010000000100000001000000010000007301000000000000000400000001000000330D68B0")), "Version-one frame bytes changed");
        using (var stream = new Firefly.Streaming.ByteArrayStream(new byte[28]))
        {
            BinaryLogFormat.WriteHeader(stream, 1, 2);
            stream.Position = 0;
            Assert(stream.Read(28).SequenceEqual(Convert.FromHexString("4B525553424C4F470100000001000000000000000200000000000000")), "Version-one header bytes changed");
            stream.Position = 0;
            Assert(BinaryLogFormat.ReadHeader(stream, 1, 2), "Firefly header round trip failed");
        }
        using (var stream = new Firefly.Streaming.ByteArrayStream(frame))
        {
            bool bad;
            Assert(BinaryLogFormat.ReadTransaction(stream, out bad).WriterVersion == new Version(1) && !bad, "Firefly frame round trip failed");
        }
        using (var stream = Streams.CreateMemoryStream())
        {
            stream.Write(Encoding.ASCII.GetBytes("hello"));
            stream.Position = 0;
            Assert(BinaryLogFormat.Fnv1a64(stream, 5) == 0xA430D84680AABD0BUL, "FNV-1a stream hash changed");
        }
    }

    private static void ValidCrcCannotReadBeyondTransactionBody()
    {
        var frame = new byte[32];
        using (var stream = new Firefly.Streaming.ByteArrayStream(frame))
        {
            stream.WriteInt32(28);
            stream.WriteInt32(1);
            stream.WriteInt32(1);
            stream.WriteInt32(1);
            stream.WriteInt32(0);
            stream.WriteInt32(1);
            stream.WriteInt32(0);
            stream.WriteUInt32(BinaryLogFormat.Crc32(frame, 4, 24));
            stream.Position = 0;
            try
            {
                bool bad;
                BinaryLogFormat.ReadTransaction(stream, out bad);
                throw new Exception("CRC bytes were consumed as a missing payload length");
            }
            catch (EndOfStreamException)
            {
            }
        }
    }

    private static void TransactionCrcRejectsEveryTruncatedTail()
    {
        var frame = SerializeFramedTransaction(FrameTransaction());
        for (var length = 1; length < frame.Length; length += 1)
        {
            using (var stream = new MemoryStream(frame.Take(length).ToArray()))
            {
                bool bad;
                Assert(BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad) == null && bad, "Truncated frame accepted");
            }
        }
        for (var k = 0; k < frame.Length; k += 1)
        {
            var damaged = (byte[])frame.Clone();
            damaged[k] ^= 1;
            using (var stream = new MemoryStream(damaged))
            {
                bool bad;
                Assert(BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad) == null && bad, "Corrupted frame accepted");
            }
        }
        using (var stream = new MemoryStream(frame))
        {
            bool bad;
            Assert(BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad).WriterVersion == new Version(1) && !bad, "Good frame rejected");
        }
        Assert(BinaryLogFormat.Crc32(Encoding.ASCII.GetBytes("123456789"), 0, 9) == 0xCBF43926, "Wrong CRC32 polynomial");
    }

    private static void WithDirectory(Action<string> Test)
    {
        var directory = Path.Combine(Path.GetTempPath(), "niveum-binlog-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            Test(directory);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static void WriteLog(string Path, ulong Schema, ulong Data, params byte[][] Frames)
    {
        using (var stream = File.Create(Path))
        {
            BinaryLogFormat.WriteHeader(stream.AsWritable(), Schema, Data);
            foreach (var frame in Frames)
            {
                BinaryLogFormat.WriteCountedBytes(stream.AsWritable(), frame);
            }
        }
    }

    private static void RecoveryUsesNewestMatchingStreamOnly()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "test.kd");
            var oldest = path + ".20261208000000-0.binlog";
            var selected = path + ".20261208000001-1.binlog";
            var mismatch = path + ".20261208000002-2.binlog";
            var schemaMismatch = path + ".20261208000003-3.binlog";
            WriteLog(oldest, 1, 2, BinaryLogFormat.SerializeTransaction(FrameTransaction(5)));
            WriteLog(selected, 1, 2, BinaryLogFormat.SerializeTransaction(FrameTransaction(1)), new byte[]
{
    1,
    2,
    3
});
            WriteLog(mismatch, 1, 9, BinaryLogFormat.SerializeTransaction(FrameTransaction(9)));
            WriteLog(schemaMismatch, 9, 2, BinaryLogFormat.SerializeTransaction(FrameTransaction(10)));
            var time = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(oldest, time.AddSeconds(-2));
            File.SetLastWriteTimeUtc(selected, time.AddSeconds(-1));
            File.SetLastWriteTimeUtc(mismatch, time);
            File.SetLastWriteTimeUtc(schemaMismatch, time.AddSeconds(1));
            var store = LoggedStore("s");
            var registry = new ChangeSerializerRegistry();
            Register(registry, store);
            var warnings = new List<string>();
            var result = BinaryLogRecovery.Recover(path, Tuple.Create(1UL, 2UL), registry, warnings.Add);
            Assert(result.SelectedFile == selected && result.AppliedTransactions == 1 && result.BadTail, "Wrong recovery selection");
            Assert(CounterValue(store.GetPartition(0).GetLastVersionContent()) == 1 && warnings.Count == 1, "Recovery continued after bad tail");
            File.WriteAllText(path + ".new", "unfinished");
            try
            {
                BinaryLogRecovery.Recover(path, Tuple.Create(1UL, 2UL), registry, null);
                throw new Exception("Pending .new accepted");
            }
            catch (IOException)
            {

            }
        });
    }

    private static void WorkerBranchesAndCreatesFilesLazily()
    {
        WithDirectory(directory =>
        {
            var store = LoggedStore("s");
            var oldPath = Path.Combine(directory, "old.binlog");
            var newPath = Path.Combine(directory, "new.binlog");
            Exception fatal = null;
            using (var log = new BinaryLogManager(oldPath, Tuple.Create(1UL, 2UL), new Version(0), ex => fatal = ex))
            {
                var serializers = new ChangeSerializerRegistry();
                var instance = new Instance(log.Append, serializers);
                Register(serializers, store);
                Assert(!File.Exists(oldPath), "Empty log created a file");
                for (var k = 0; k < 40; k += 1)
                {
                    Write(instance, store);
                }
                using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
                {
                    snapshot.BeginTrackSnapshotVersions();
                    snapshot.CheckReaderVersioned(store, 0, v => CounterValue(v));
                    for (var k = 0; k < 60; k += 1)
                    {
                        Write(instance, store);
                    }
                    var installed = false;
                    log.AddSnapshotCheckpoint(snapshot.EndTrackSnapshotVersions(), snapshot.GetReaderVersion(), newPath, Tuple.Create(1UL, 3UL), () =>
                    {
                        Assert(File.Exists(oldPath) && File.Exists(newPath), "Old log removed before install");
                        installed = true;
                    });
                    Assert(installed && !File.Exists(oldPath), "SnapshotCheckpoint did not switch");
                }
                using (var stream = new FileStream(newPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    Assert(BinaryLogFormat.ReadHeader(stream.AsReadable(), 1, 3), "Wrong branch hash");
                    var versions = new List<int>();
                    bool bad;
                    TransactionInfo transaction;
                    while ((transaction = BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad)) != null)
                    {
                        versions.Add((int)transaction.WriterVersion);
                    }
                    Assert(!bad && versions.SequenceEqual(Enumerable.Range(41, 60)), "Branch lost or duplicated transactions");
                }
                log.Close(true);
                Assert(!File.Exists(newPath) && fatal == null, "Clean shutdown left a log or failed");
            }
        });
    }

    private static void FailedCheckpointKeepsOldLog()
    {
        WithDirectory(directory =>
        {
            var store = LoggedStore("s");
            var oldPath = Path.Combine(directory, "old.binlog");
            var expected = new IOException("install failed");
            Exception fatal = null;
            using (var log = new BinaryLogManager(oldPath, Tuple.Create(1UL, 2UL), new Version(0), ex => fatal = ex))
            {
                var serializers = new ChangeSerializerRegistry();
                var instance = new Instance(log.Append, serializers);
                Register(serializers, store);
                Write(instance, store);
                using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
                {
                    snapshot.BeginTrackSnapshotVersions();
                    snapshot.CheckReaderVersioned(store, 0, v => CounterValue(v));
                    Write(instance, store);
                    var interrupted = false;
                    try
                    {
                        log.AddSnapshotCheckpoint(snapshot.EndTrackSnapshotVersions(), snapshot.GetReaderVersion(), Path.Combine(directory, "new.binlog"), Tuple.Create(1UL, 3UL), () =>
                        {
                            throw expected;
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        interrupted = true;
                    }
                    Assert(interrupted, "Failed checkpoint was reported as completed");
                    Assert(File.Exists(oldPath), "Old log deleted after failed install");
                }
            }
            Assert(ReferenceEquals(fatal, expected), "Checkpoint failure was not delivered to FatalError");
        });
    }

    private static void SnapshotIdentityUsesStoredSchemaIdentifier()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "snapshot.kd");
            using (var stream = File.Create(path))
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Encoding.ASCII.GetBytes("KRUSDATA"));
                writer.Write(123UL);
                writer.Write(3L);
                writer.Write(new byte[]
                {
                    1,
                    2,
                    3
                });
                writer.Write(2L);
                writer.Write(new byte[]
                {
                    4,
                    5
                });
            }
            var first = BinaryLogFormat.HashSnapshot(path);
            Assert(first.Item1 == 123UL, "Snapshot identity must reuse the stored schema identifier");
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Write))
            {
                stream.Position = 24;
                stream.WriteByte(9);
            }
            var changedSchemaBytes = BinaryLogFormat.HashSnapshot(path);
            Assert(changedSchemaBytes.Equals(first), "Serialized schema bytes must not be hashed again");
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Write))
            {
                stream.Position = stream.Length - 1;
                stream.WriteByte(6);
            }
            var second = BinaryLogFormat.HashSnapshot(path);
            Assert(first.Item1 == second.Item1 && first.Item2 != second.Item2, "Data hash must change independently of schema identifier");
            using (var stream = File.Open(path, FileMode.Open, FileAccess.Write))
            using (var writer = new BinaryWriter(stream))
            {
                stream.Position = 8;
                writer.Write(456UL);
            }
            var changedIdentifier = BinaryLogFormat.HashSnapshot(path);
            Assert(changedIdentifier.Item1 == 456UL && changedIdentifier.Item2 == second.Item2, "Stored schema identifier was ignored");
            using (var stream = new MemoryStream())
            {
                BinaryLogFormat.WriteHeader(stream.AsWritable(), second.Item1, second.Item2);
                stream.Position = 0;
                Assert(BinaryLogFormat.ReadHeader(stream.AsReadable(), second.Item1, second.Item2), "Matching identifier rejected");
                stream.Position = 0;
                Assert(!BinaryLogFormat.ReadHeader(stream.AsReadable(), changedIdentifier.Item1, changedIdentifier.Item2), "Mismatched schema identifier accepted");
            }
        });
    }

    private static void ConcurrentWriterSurvivesRepeatedCheckpointSwitches()
    {
        WithDirectory(directory =>
        {
            var a = LoggedStore("a");
            var b = LoggedStore("b");
            var path = Path.Combine(directory, "initial.binlog");
            var hashes = Tuple.Create(1UL, 1UL);
            Exception fatal = null;
            using (var log = new BinaryLogManager(path, hashes, new Version(0), ex => fatal = ex))
            {
                var serializers = new ChangeSerializerRegistry();
                var instance = new Instance(log.Append, serializers);
                Register(serializers, a);
                Register(serializers, b);
                var writer = Task.Run(() =>
                {
                    for (var n = 0; n < 200; n += 1)
                    {
                        Write(instance, a, b);
                        Thread.Sleep(1);
                    }
                });
                var baseline = 0;
                for (var n = 0; n < 10; n += 1)
                {
                    using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
                    {
                        snapshot.BeginTrackSnapshotVersions();
                        baseline = snapshot.CheckReaderVersioned(a, 0, v => CounterValue(v));
                        Assert(snapshot.CheckReaderVersioned(b, 0, v => CounterValue(v)) == baseline, "Torn snapshot");
                        Thread.Sleep(3);
                        path = Path.Combine(directory, "branch" + n + ".binlog");
                        hashes = Tuple.Create(1UL, (ulong)n + 2);
                        log.AddSnapshotCheckpoint(snapshot.EndTrackSnapshotVersions(), snapshot.GetReaderVersion(), path, hashes, () =>
{

});
                    }
                }
                writer.GetAwaiter().GetResult();
                log.Close(false);
                var restoredA = LoggedStore("a");
                var restoredB = LoggedStore("b");
                restoredA.GetPartition(0).PutVersion(new Version(0), CounterState(baseline));
                restoredB.GetPartition(0).PutVersion(new Version(0), CounterState(baseline));
                var registry = new ChangeSerializerRegistry();
                Register(registry, restoredA);
                Register(registry, restoredB);
                var count = 0;
                if (File.Exists(path))
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        Assert(BinaryLogFormat.ReadHeader(stream.AsReadable(), hashes.Item1, hashes.Item2), "Wrong final branch header");
                        bool bad;
                        TransactionInfo transaction;
                        while ((transaction = BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad)) != null)
                        {
                            registry.Apply(transaction);
                            count += 1;
                        }
                        Assert(!bad, "Writer produced a bad tail");
                    }
                }
                Assert(count == 200 - baseline, "Lost or duplicated transactions during catch-up");
                Assert(CounterValue(restoredA.GetPartition(0).GetLastVersionContent()) == 200 && CounterValue(restoredB.GetPartition(0).GetLastVersionContent()) == 200 && fatal == null, "Concurrent replay mismatch");
            }
        });
    }

    private static void NoopDictionaryTransactionDoesNotCreateAFile()
    {
        WithDirectory(directory =>
        {
            var path = Path.Combine(directory, "empty.binlog");
            var store = new VersionedStore<IImmutableSortedDictionary<int, int>>(new[]
{
    "dictionary"
}, () => new ImmutableSortedDictionary<int, int>());

            using (var log = new BinaryLogManager(path, Tuple.Create(1UL, 2UL), new Version(0), ex =>
{
    throw ex;
}))
            {
                var serializers = new ChangeSerializerRegistry();
                var instance = new Instance(log.Append, serializers);
                Register(serializers, store);
                using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
                {
                    transaction.UpdateVersioned(store, 0, dictionary => dictionary.RemoveAll());
                    transaction.Commit();
                }
                log.Close(false);
                Assert(!File.Exists(path), "No-op transaction created a binlog");
            }
        });
    }

    private static void UnsafeLogRangeIsFatal()
    {
        WithDirectory(directory =>
        {
            using (var failed = new ManualResetEventSlim())
            using (var log = new BinaryLogManager(Path.Combine(directory, "unsafe.binlog"), Tuple.Create(1UL, 2UL), new Version(0), ex => failed.Set()))
            {
                AppendFrame(log, Version.WindowSize);
                Assert(failed.Wait(TimeSpan.FromSeconds(10)), "Unsafe range did not trigger fatal handling");
            }
        });
    }

    private static void MultiwriterCheckpointStress()
    {
        WithDirectory(directory =>
        {
            const int writerCount = 8;
            const int partitionCount = 8;
            const int writesPerWriter = 10000;
            var a = Store("a", partitionCount);

            var b = Store("b", partitionCount);

            var path = Path.Combine(directory, "initial.binlog");
            var hashes = Tuple.Create(1UL, 1UL);
            Exception fatal = null;
            using (var start = new ManualResetEventSlim())
            using (var ready = new CountdownEvent(writerCount))
            using (var log = new BinaryLogManager(path, hashes, new Version(0), ex => fatal = ex))
            {
                var serializers = new ChangeSerializerRegistry();
                var instance = new Instance(log.Append, serializers);
                Register(serializers, a);
                Register(serializers, b);
                var writers = Enumerable.Range(0, writerCount).Select(id => Task.Factory.StartNew(() =>
                {
                    ready.Signal();
                    start.Wait();
                    for (var n = 0; n < writesPerWriter; n += 1)
                    {
                        var partition = (n + id) % partitionCount;
                        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
                        {
                            transaction.UpdateVersioned(a, partition, value => SetCounter(value, CounterValue(value) + 1));
                            transaction.UpdateVersioned(b, partition, value => SetCounter(value, CounterValue(value) + 1));
                            transaction.Commit();
                        }
                        if (n % 16 == 0)
                        {
                            Thread.Yield();
                        }
                    }
                }, TaskCreationOptions.LongRunning)).ToArray();
                Assert(ready.Wait(TimeSpan.FromSeconds(10)), "Stress writers did not start");
                start.Set();
                var baseline = new int[partitionCount];
                for (var checkpoint = 0; checkpoint < 20; checkpoint += 1)
                {
                    using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
                    {
                        snapshot.BeginTrackSnapshotVersions();
                        for (var p = 0; p < partitionCount; p += 1)
                        {
                            baseline[p] = snapshot.CheckReaderVersioned(a, p, value => CounterValue(value));
                            Assert(snapshot.CheckReaderVersioned(b, p, value => CounterValue(value)) == baseline[p], "Stress snapshot split a transaction");
                        }
                        Thread.Sleep(1);
                        path = Path.Combine(directory, "branch" + checkpoint + ".binlog");
                        hashes = Tuple.Create(1UL, (ulong)checkpoint + 2);
                        log.AddSnapshotCheckpoint(snapshot.EndTrackSnapshotVersions(), snapshot.GetReaderVersion(), path, hashes, () =>
{

});
                    }
                }
                Assert(Task.WaitAll(writers, TimeSpan.FromSeconds(30)), "Stress writers did not finish");
                log.Close(false);
                var restoredA = Store("a", partitionCount);

                var restoredB = Store("b", partitionCount);

                for (var p = 0; p < partitionCount; p += 1)
                {
                    restoredA.GetPartition(p).PutVersion(new Version(0), CounterState(baseline[p]));
                    restoredB.GetPartition(p).PutVersion(new Version(0), CounterState(baseline[p]));
                }
                var registry = new ChangeSerializerRegistry();
                Register(registry, restoredA);
                Register(registry, restoredB);
                var frames = 0;
                var seenVersions = new HashSet<int>();
                var lastPartitionVersions = new int[partitionCount * 2];
                if (File.Exists(path))
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        Assert(BinaryLogFormat.ReadHeader(stream.AsReadable(), hashes.Item1, hashes.Item2), "Stress branch header mismatch");
                        bool bad;
                        TransactionInfo transaction;
                        while ((transaction = BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad)) != null)
                        {
                            var version = (int)transaction.WriterVersion;
                            Assert(seenVersions.Add(version), "Stress log duplicated a transaction");
                            foreach (var change in transaction.Changes)
                            {
                                var slot = (change.Path[0] == "a" ? 0 : partitionCount) + change.PartitionIndex;
                                Assert(version > lastPartitionVersions[slot], "Stress log reversed partition commit order");
                                lastPartitionVersions[slot] = version;
                            }
                            registry.Apply(transaction);
                            frames += 1;
                        }
                        Assert(!bad, "Stress log has a bad tail");
                    }
                }
                Assert(frames == writerCount * writesPerWriter - baseline.Sum(), "Stress log lost or duplicated transactions");
                for (var p = 0; p < partitionCount; p += 1)
                {
                    Assert(CounterValue(restoredA.GetPartition(p).GetLastVersionContent()) == writesPerWriter && CounterValue(restoredB.GetPartition(p).GetLastVersionContent()) == writesPerWriter, "Stress replay partition mismatch");
                }
                Assert(fatal == null, "Stress writer encountered a fatal error: " + fatal);
            }
        });
    }
}
