using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krustallos;
using Firefly.Streaming;
using Version = Krustallos.Version;

public static partial class Program
{
    private static Action[] TrackingDictionaryTests()
    {
        return new Action[]
        {
            TrackingCoalescesAndCancelsChanges,
            TrackingClearResetsJournal,
            TrackingBranchesAreIndependent,
            TrackingUsesIndexComparer,
            TrackingInterfacePreservesReadOperations,
            TransactionWrapsDictionariesForLoggedCommit,
            UnloggedDictionaryUpdateDoesNotWrap,
            TransactionApiRequiresDictionaryStores,
            ExplicitAndInferredDictionaryUpdatesShareTracking,
            SnapshotMetadataIncludesUnchangedPartitions,
            TrackingCommitPublishesValuesWithoutJournal,
            TrackingRollbackDiscardsJournal,
            TrackingSerializationFailureRollsBackAllPartitions,
            TrackingUsesLatestStateAndPreservesReaders,
            TrackingHandlesWholeDictionaryReplacement,
            TrackingConcurrentCheckpointsReplayJournals
        };
    }

    private static void TrackingCoalescesAndCancelsChanges()
    {
        var original = new ImmutableSortedDictionary<int, string>().Add(1, "original").Add(2, "keep");
        var tracked = new TrackingImmutableSortedDictionary<int, string>(original);
        var changed = tracked.SetItem(1, "first").SetItem(1, "second").Add(3, "new").Remove(3);
        Assert(changed.Changes.Count == 1 && changed.Changes.TryGetValue(1).Value.Value == "second", "Repeated writes did not coalesce");
        var restored = changed.SetItem(1, "original");
        Assert(restored.Changes.Count == 0 && !restored.Cleared, "Restoring original value did not cancel change");
        var removed = tracked.Remove(1);
        Assert(removed.Changes.TryGetValue(1).Value.OnNone, "Removal did not record a tombstone");
        Assert(removed.Add(1, "original").Changes.Count == 0, "Remove then restore did not cancel");
        Assert(tracked.Values.SequenceEqual(original) && tracked.Changes.Count == 0, "Mutation changed an earlier tracking state");
    }

    private static void TrackingClearResetsJournal()
    {
        var original = new ImmutableSortedDictionary<int, int>().Add(1, 1001).Add(2, 2002);
        var cleared = new TrackingImmutableSortedDictionary<int, int>(original).SetItem(1, 1003).RemoveAll();
        Assert(cleared.Cleared && cleared.Count == 0 && cleared.Changes.Count == 0, "Clear did not reset prior changes");
        var after = cleared.Add(3, 3003).Add(4, 4004).Remove(3);
        Assert(after.Cleared && after.Changes.Count == 1 && after.Changes.TryGetValue(4).Value.Value == 4004, "Post-clear changes were not coalesced");
        var codec = DictionaryCodec();
        Assert(codec.Decode(original, codec.Encode(after)).SequenceEqual(after), "Clear plus puts did not replay");
        var empty = new TrackingImmutableSortedDictionary<int, int>(new ImmutableSortedDictionary<int, int>()).Add(1, 1001).RemoveAll();
        Assert(!empty.Cleared && empty.Changes.Count == 0, "Clear of newly inserted values did not cancel");
    }

    private static void TrackingBranchesAreIndependent()
    {
        var original = new ImmutableSortedDictionary<int, int>().Add(1, 1001);
        var root = new TrackingImmutableSortedDictionary<int, int>(original);
        var discarded = root.Add(2, 2002).RemoveAll().Add(9, 9009);
        var returned = root.SetItem(1, 1002);
        Assert(returned.Changes.Count == 1 && !returned.Cleared && !returned.ContainsKey(9), "Discarded branch contaminated journal");
        Assert(discarded.Changes.Count == 1 && discarded.Cleared && !root.Cleared && root.Changes.Count == 0, "Branches shared mutable journal state");
        try
        {
            root.RemoveRange(new[]
            {
                1,
                99
            });
            throw new Exception("Missing-key remove did not fail");
        }
        catch (InvalidOperationException)
        {

        }
        Assert(root.Count == 1 && root.Changes.Count == 0, "Failed mutation changed original tracking state");
    }

    private static void TrackingUsesIndexComparer()
    {
        var original = new ImmutableSortedDictionary<string, int>(StringComparer.OrdinalIgnoreCase).Add("key", 1);
        var tracked = new TrackingImmutableSortedDictionary<string, int>(original).SetItem("KEY", 2).SetItem("Key", 3);
        Assert(ReferenceEquals(original.Compare, tracked.Compare) && ReferenceEquals(original.Compare, tracked.Changes.Compare), "Journal did not reuse the comparison functor");
        Assert(typeof(ImmutableSortedDictionary<string, int>).GetProperty("Compare").GetSetMethod(true) == null, "Comparison functor is writable");
        Assert(tracked.Changes.Count == 1 && tracked.Changes.TryGetValue("key").Value.Value == 3, "Journal did not use values' key comparer");
        Assert(tracked.SetItem("kEy", 1).Changes.Count == 0, "Equivalent key did not cancel restored value");
        var reversed = new TrackingImmutableSortedDictionary<int, int>(new ImmutableSortedDictionary<int, int>(true)).Add(1, 10).Add(2, 20);
        Assert(reversed.Changes.Select(p => p.Key).SequenceEqual(new[]
{
    2,
    1
}), "Journal lost descending key ordering");
    }

    private static void TrackingInterfacePreservesReadOperations()
    {
        var original = new ImmutableSortedDictionary<int, int>().Add(3, 30).Add(1, 10).Add(2, 20);
        IImmutableSortedDictionary<int, int> tracked = new TrackingImmutableSortedDictionary<int, int>(original);
        tracked = tracked.AddIfNotExist(2, -1).SetItemIfExist(9, 90).RemoveIfExist(9).AddOrSetItem(4, 40);
        var expected = original.Add(4, 40);
        Assert(tracked.SequenceEqual(expected) && tracked.Range(2, 4, 1, 2).SequenceEqual(expected.Range(2, 4, 1, 2)), "Interface range enumeration changed");
        Assert(tracked.RangeByIndex(1, 2).SequenceEqual(expected.RangeByIndex(1, 2)) && tracked.RangeReversed(1, 4).SequenceEqual(expected.RangeReversed(1, 4)), "Interface positional/reversed reads changed");
        Assert(tracked.RangeByIndexReversed(0, 2).SequenceEqual(expected.RangeByIndexReversed(0, 2)) && tracked.RangeCount(2, 4) == 3, "Interface count/reversed-index reads changed");
        Assert(tracked.TryGetValueByIndex(1).Value == 20 && tracked.TryGetPairByIndex(2).Value.Key == 3 && tracked.TryGetMinPair().Value.Key == 1 && tracked.TryGetMaxPair().Value.Key == 4, "Interface indexed/extreme lookup changed");
        Assert(tracked.TryGetMin().Value == 10 && tracked.TryGetMax().Value == 40 && tracked.GetIndexStartWithKey(2) == 1 && tracked.GetIndexEndWithKey(3) == 2 && tracked.GetOrCreate(9, () => 90) == 90, "Interface lookup changed");
        Assert(((TrackingImmutableSortedDictionary<int, int>)tracked).Changes.Count == 1, "No-op methods produced changes");
    }

    private static VersionedStore<IImmutableSortedDictionary<int, int>> TrackingStore(string Name)
    {
        var store = new VersionedStore<IImmutableSortedDictionary<int, int>>(new[]
{
    Name
}, () => new ImmutableSortedDictionary<int, int>());

        return store;
    }

    private static void TransactionWrapsDictionariesForLoggedCommit()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var instance = new Instance(log.Append, serializers);
        var store = TrackingStore("dictionary");
        Register(serializers, store);
        IImmutableSortedDictionary<int, int> initial = new ImmutableSortedDictionary<int, int>();
        for (var key = 0; key < 1024; key += 1)
        {
            initial = initial.Add(key, key * 1000);
        }
        store.GetPartition(0).PutVersion(new Version(0), initial);
        var calls = 0;
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(store, 0, dictionary =>
            {
                calls += 1;
                if (calls == 2)
                {
                    Assert(dictionary is TrackingImmutableSortedDictionary<int, int>, "Transaction did not wrap the commit state");
                }
                return dictionary.SetItem(5, 5001);
            });
            transaction.Commit();
        }
        Assert(log.Transactions.Single().Changes.Single().Payload.Length == 9, "Single-key update logged the whole dictionary");
        Assert(store.GetPartition(0).GetLastVersionContent() is ImmutableSortedDictionary<int, int>, "Transaction published its tracking wrapper");
    }

    private static void UnloggedDictionaryUpdateDoesNotWrap()
    {
        var instance = new Instance(null, null);
        var store = TrackingStore("dictionary");
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(store, 0, dictionary =>
            {
                Assert(dictionary is ImmutableSortedDictionary<int, int>, "Unlogged transaction allocated a tracking wrapper");
                return dictionary.Add(1, 1001);
            });
            transaction.Commit();
        }
        Assert(store.GetPartition(0).GetLastVersionContent().Count == 1, "Unlogged dictionary update was lost");
    }

    private static void TransactionApiRequiresDictionaryStores()
    {
        var methods = typeof(Transaction).GetMethods().Where(Method => Method.Name == "UpdateVersioned" || Method.Name == "CheckReaderVersioned").ToArray();
        Assert(methods.Length == 2, "Transaction exposes a whole-value overload");
        foreach (var method in methods)
        {
            var storeType = method.GetParameters()[0].ParameterType;
            var valueType = storeType.GetGenericArguments()[0];
            Assert(valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(IImmutableSortedDictionary<,>), "Transaction accepts an arbitrary partition state");
        }
    }

    private static void ExplicitAndInferredDictionaryUpdatesShareTracking()
    {
        var log = new CaptureLog();
        var registry = new ChangeSerializerRegistry();
        var store = TrackingStore("dictionary");
        Register(registry, store);
        var instance = new Instance(log.Append, registry);
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned<int, int>(store, 0, dictionary => dictionary.Add(1, 1001));
            transaction.UpdateVersioned(store, 0, dictionary => dictionary.Add(2, 2002));
            transaction.Commit();
        }
        var value = store.GetPartition(0).GetLastVersionContent();
        var payload = log.Transactions.Single().Changes.Single().Payload;
        var restored = DictionaryCodec().Decode(new ImmutableSortedDictionary<int, int>(), payload);
        Assert(payload[0] == 0 && value is ImmutableSortedDictionary<int, int> && restored.Count == 2 && restored.SequenceEqual(value), "Explicit generic arguments bypassed dictionary tracking");
    }

    private static void SnapshotMetadataIncludesUnchangedPartitions()
    {
        var log = new CaptureLog();
        var registry = new ChangeSerializerRegistry();
        var a = TrackingStore("a");
        var b = TrackingStore("b");
        Register(registry, a);
        Register(registry, b);
        var instance = new Instance(log.Append, registry);
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(a, 0, dictionary => dictionary.Add(1, 1001));
            transaction.UpdateVersioned(b, 0, dictionary => dictionary.RemoveAll());
            transaction.Commit();
        }
        var snapshot = log.Snapshots.Single();
        Assert(snapshot.Partitions.Length == 2 && snapshot.Partitions.Contains(a.GetPartition(0)) && snapshot.Partitions.Contains(b.GetPartition(0)), "Snapshot metadata dropped a touched partition with an empty payload");
        Assert(log.Transactions.Single().Changes.Count(Change => Change.Payload.Length == 0) == 1, "Expected one unchanged partition in the serialized transaction");
    }

    private static void TrackingCommitPublishesValuesWithoutJournal()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var instance = new Instance(log.Append, serializers);
        var store = TrackingStore("dictionary");
        Register(serializers, store);
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(store, 0, dictionary => dictionary.Add(1, 1001));
            transaction.UpdateVersioned(store, 0, dictionary =>
            {
                var discarded = dictionary.Add(9, 9009);
                return dictionary.SetItem(1, 1002).Add(2, 2002).Remove(2);
            });
            transaction.Commit();
        }
        Assert(store.GetPartition(0).GetLastVersionContent() is ImmutableSortedDictionary<int, int>, "Published partition retained tracking journal");
        var restored = TrackingStore("dictionary");
        var registry = new ChangeSerializerRegistry();
        Register(registry, restored);
        registry.Apply(log.Transactions.Single());
        Assert(restored.GetPartition(0).GetLastVersionContent().Single().Value == 1002, "Commit logged discarded/intermediate changes");
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(store, 0, dictionary => dictionary.SetItem(1, 1003));
            transaction.Commit();
        }
        registry.Apply(log.Transactions.Last());
        Assert(restored.GetPartition(0).GetLastVersionContent().Single().Value == 1003, "A later transaction inherited an earlier journal");
    }

    private static void TrackingRollbackDiscardsJournal()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var instance = new Instance(log.Append, serializers);
        var a = TrackingStore("a");
        Register(serializers, a);
        var b = TrackingStore("b");
        Register(serializers, b);
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(a, 0, dictionary => dictionary.Add(1, 1001));
            var calls = 0;
            transaction.UpdateVersioned(b, 0, dictionary =>
            {
                calls += 1;
                return calls == 1 ? dictionary.Add(2, 2002) : throw new ApplicationException();
            });
            try
            {
                transaction.Commit();
                throw new Exception("Expected rollback");
            }
            catch (ApplicationException)
            {

            }
        }
        Assert(log.Transactions.Count == 0 && a.GetPartition(0).GetLastVersionContent().Count == 0 && b.GetPartition(0).GetLastVersionContent().Count == 0, "Rollback retained changes or journals");
        Assert(a.GetPartition(0).TryGetLastVersion().OnNone && b.GetPartition(0).TryGetLastVersion().OnNone, "Rollback left tentative tracking roots");
    }

    private static void TrackingHandlesWholeDictionaryReplacement()
    {
        var codec = DictionaryCodec();
        IImmutableSortedDictionary<int, int> before = new ImmutableSortedDictionary<int, int>().Add(1, 1001);
        IImmutableSortedDictionary<int, int> replacement = new ImmutableSortedDictionary<int, int>().Add(2, 2002);
        Assert(codec.Decode(before, codec.Encode(replacement)).SequenceEqual(replacement), "Untracked whole-state replacement did not replay");
    }

    private static void TrackingSerializationFailureRollsBackAllPartitions()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var instance = new Instance(log.Append, serializers);
        var a = TrackingStore("a");
        Register(serializers, a);
        var b = TrackingStore("b");
        var failing = new DictionarySerializer<int, int>(value =>
{
    throw new ApplicationException("serialization failed");
}, bytes => BitConverter.ToInt32(bytes, 0), value => value / 1000, BitConverter.GetBytes, bytes => BitConverter.ToInt32(bytes, 0));
        Register(serializers, b, failing);
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(a, 0, dictionary => dictionary.Add(1, 1001));
            transaction.UpdateVersioned(b, 0, dictionary => dictionary.Add(2, 2002));
            try
            {
                transaction.Commit();
                throw new Exception("Expected serialization failure");
            }
            catch (ApplicationException)
            {

            }
        }
        Assert(log.Transactions.Count == 0 && a.GetPartition(0).TryGetLastVersion().OnNone && b.GetPartition(0).TryGetLastVersion().OnNone, "Serialization failure retained tentative values or journals");
    }

    private static void TrackingUsesLatestStateAndPreservesReaders()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var instance = new Instance(log.Append, serializers);
        var store = TrackingStore("dictionary");
        Register(serializers, store);
        store.GetPartition(0).PutVersion(new Version(0), new ImmutableSortedDictionary<int, int>().Add(1, 1001));
        using (var reader = new Transaction(instance, IsolationLevel.Snapshot))
        using (var staged = new Transaction(instance, IsolationLevel.Snapshot))
        {
            Assert(reader.CheckReaderVersioned(store, 0, dictionary => dictionary.TryGetValue(1).Value) == 1001, "Initial reader view wrong");
            staged.UpdateVersioned(store, 0, dictionary => dictionary.SetItem(1, dictionary.TryGetValue(1).Value + 1));
            using (var concurrent = new Transaction(instance, IsolationLevel.Snapshot))
            {
                concurrent.UpdateVersioned(store, 0, dictionary => dictionary.SetItem(1, 1005));
                concurrent.Commit();
            }
            staged.Commit();
            Assert(store.GetPartition(0).GetLastVersionContent().TryGetValue(1).Value == 1006, "Tracking started from stale preview state");
            Assert(reader.CheckReaderVersioned(store, 0, dictionary => dictionary.TryGetValue(1).Value) == 1001, "Tracking mutated an older reader root");
        }
        IImmutableSortedDictionary<int, int> restored = new ImmutableSortedDictionary<int, int>().Add(1, 1001);
        var codec = DictionaryCodec();
        foreach (var transaction in log.Transactions)
        {
            restored = codec.Decode(restored, transaction.Changes.Single().Payload);
        }
        Assert(restored.TryGetValue(1).Value == 1006, "Commit-time journals did not replay the latest state");
    }

    private static void TrackingConcurrentCheckpointsReplayJournals()
    {
        WithDirectory(directory =>
        {
            const int writersCount = 8;
            const int writesPerWriter = 2000;
            var codec = new DictionarySerializer<int, int>(BitConverter.GetBytes, bytes => BitConverter.ToInt32(bytes, 0), value => value / 100000, BitConverter.GetBytes, bytes => BitConverter.ToInt32(bytes, 0));
            var store = TrackingStore("dictionary");

            IImmutableSortedDictionary<int, int> initial = new ImmutableSortedDictionary<int, int>();
            for (var id = 0; id < writersCount; id += 1)
            {
                initial = initial.Add(id, id * 100000);
            }
            store.GetPartition(0).PutVersion(new Version(0), initial);
            var path = Path.Combine(directory, "initial.binlog");
            var hashes = Tuple.Create(1UL, 1UL);
            Exception fatal = null;
            using (var start = new ManualResetEventSlim())
            using (var ready = new CountdownEvent(writersCount))
            using (var log = new BinaryLogManager(path, hashes, new Version(0), ex => fatal = ex))
            {
                var serializers = new ChangeSerializerRegistry();
                var instance = new Instance(log.Append, serializers);
                Register(serializers, store, codec);
                var writers = Enumerable.Range(0, writersCount).Select(id => Task.Factory.StartNew(() =>
                {
                    ready.Signal();
                    start.Wait();
                    for (var n = 0; n < writesPerWriter; n += 1)
                    {
                        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
                        {
                            transaction.UpdateVersioned(store, 0, dictionary => dictionary.SetItem(id, dictionary.TryGetValue(id).Value + 1));
                            transaction.Commit();
                        }
                    }
                }, TaskCreationOptions.LongRunning)).ToArray();
                Assert(ready.Wait(TimeSpan.FromSeconds(10)), "Tracking writers did not start");
                start.Set();
                var baseline = initial;
                for (var checkpoint = 0; checkpoint < 5; checkpoint += 1)
                {
                    using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
                    {
                        snapshot.BeginTrackSnapshotVersions();
                        baseline = snapshot.CheckReaderVersioned(store, 0, dictionary => dictionary);
                        Assert(baseline is ImmutableSortedDictionary<int, int>, "Snapshot selected an unpublished journal");
                        Thread.Sleep(1);
                        path = Path.Combine(directory, "branch" + checkpoint + ".binlog");
                        hashes = Tuple.Create(1UL, (ulong)checkpoint + 2);
                        log.AddSnapshotCheckpoint(snapshot.EndTrackSnapshotVersions(), snapshot.GetReaderVersion(), path, hashes, () =>
{

});
                    }
                }
                Assert(Task.WaitAll(writers, TimeSpan.FromSeconds(30)), "Tracking writers timed out");
                log.Close(false);
                var restored = baseline;
                var frames = 0;
                var versions = new HashSet<int>();
                if (File.Exists(path))
                {
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        Assert(BinaryLogFormat.ReadHeader(stream.AsReadable(), hashes.Item1, hashes.Item2), "Tracking branch hash mismatch");
                        bool bad;
                        TransactionInfo transaction;
                        while ((transaction = BinaryLogFormat.ReadTransaction(stream.AsReadableSeekable(), out bad)) != null)
                        {
                            Assert(versions.Add((int)transaction.WriterVersion), "Tracking transaction duplicated");
                            restored = codec.Decode(restored, transaction.Changes.Single().Payload);
                            frames += 1;
                        }
                        Assert(!bad, "Tracking branch has bad tail");
                    }
                }
                Assert(frames == writersCount * writesPerWriter - baseline.Sum(p => p.Value - p.Key * 100000), "Tracking branch lost or duplicated transactions");
                Assert(restored.All(p => p.Value == p.Key * 100000 + writesPerWriter) && restored.Count == writersCount && fatal == null, "Concurrent journal replay mismatch");
                Assert(store.GetPartition(0).GetLastVersionContent() is ImmutableSortedDictionary<int, int>, "Concurrent commit retained a journal");
            }
        });
    }
}
