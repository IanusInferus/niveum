using System;
using System.Data;
using System.Linq;
using Krustallos;
using Version = Krustallos.Version;

public static partial class Program
{
    private static Action[] ComposedUpdateTests()
    {
        return new Action[]
        {
            ComposedUpdatesPublishOnlyFinalPartitionState,
            ComposedUpdatesPreserveOrderAndReadYourWrites,
            ManyPartitionUpdatesDoNotRequireRecursiveComposition,
            ComposedDictionaryReplacementReplaysCompletely
        };
    }

    private static void ComposedUpdatesPublishOnlyFinalPartitionState()
    {
        var log = new CaptureLog();
        var registry = new ChangeSerializerRegistry();
        var store = TrackingStore("dictionary");
        var partition = store.GetPartition(0);
        var original = new ImmutableSortedDictionary<int, int>().Add(1, 1001);
        partition.PutVersion(new Version(0), original);
        var codec = DictionaryCodec();
        var serializeCount = 0;
        registry.Register(store, value =>
        {
            serializeCount += 1;
            Assert(value is TrackingImmutableSortedDictionary<int, int>, "Composition unwrapped before serialization");
            Assert(ReferenceEquals(partition.GetLastVersionContent(), original), "Final state was published before serialization completed");
            return codec.Encode(value);
        }, codec.Decode);
        var instance = new Instance(log.Append, registry);
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(store, 0, dictionary =>
            {
                Assert(ReferenceEquals(partition.GetLastVersionContent(), original), "A tracking or intermediate state was published before composition completed");
                return dictionary.SetItem(1, 1002).Add(2, 2002);
            });
            transaction.UpdateVersioned(store, 0, dictionary =>
            {
                Assert(ReferenceEquals(partition.GetLastVersionContent(), original), "An intermediate transform result was published");
                return dictionary.SetItem(1, 1003).Remove(2);
            });
            transaction.Commit();
        }
        var value = partition.GetLastVersionContent();
        Assert(value is ImmutableSortedDictionary<int, int> && value.Single().Value == 1003, "Final composed state was not published as plain values");
        var payload = log.Transactions.Single().Changes.Single().Payload;
        Assert(serializeCount == 1 && payload.Length == 9 && codec.Decode(original, payload).SequenceEqual(value), "Composition lost coalescing or serialized after unwrapping");
    }

    private static void ComposedUpdatesPreserveOrderAndReadYourWrites()
    {
        var log = new CaptureLog();
        var registry = new ChangeSerializerRegistry();
        var store = Store("counter");
        Register(registry, store);
        var instance = new Instance(log.Append, registry);
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(store, 0, value => SetCounter(value, CounterValue(value) + 1));
            transaction.UpdateVersioned(store, 0, value => SetCounter(value, CounterValue(value) * 10));
            transaction.UpdateVersioned(store, 0, value => SetCounter(value, CounterValue(value) + 3));
            Assert(transaction.CheckReaderVersioned(store, 0, value => CounterValue(value)) == 13, "Staged updates lost their order");
            Write(instance, store);
            Assert(transaction.CheckReaderVersioned(store, 0, value => CounterValue(value)) == 13, "Concurrent commit changed read-your-writes");
            transaction.Commit();
        }
        Assert(CounterValue(store.GetPartition(0).GetLastVersionContent()) == 23, "Composition did not transform the latest state in staging order");
        Assert(BitConverter.ToInt32(log.Transactions.Last().Changes.Single().Payload, 0) == 23, "Composed counter state was not logged");
    }

    private static void ManyPartitionUpdatesDoNotRequireRecursiveComposition()
    {
        const int count = 20000;
        var instance = new Instance(null, null);
        var store = Store("counter");
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            for (var index = 0; index < count; index += 1)
            {
                transaction.UpdateVersioned(store, 0, value => SetCounter(value, CounterValue(value) + 1));
            }
            Assert(transaction.CheckReaderVersioned(store, 0, value => CounterValue(value)) == count, "Large batch preview lost updates");
            transaction.Commit();
        }
        Assert(CounterValue(store.GetPartition(0).GetLastVersionContent()) == count, "Large composed batch lost updates");
    }

    private static void ComposedDictionaryReplacementReplaysCompletely()
    {
        var log = new CaptureLog();
        var registry = new ChangeSerializerRegistry();
        var store = TrackingStore("dictionary");
        Register(registry, store);
        var instance = new Instance(log.Append, registry);
        var original = new ImmutableSortedDictionary<int, int>().Add(1, 1001);
        store.GetPartition(0).PutVersion(new Version(0), original);
        using (var transaction = new Transaction(instance, IsolationLevel.Snapshot))
        {
            transaction.UpdateVersioned(store, 0, dictionary => new ImmutableSortedDictionary<int, int>().Add(2, 2002));
            transaction.UpdateVersioned(store, 0, dictionary => dictionary.Add(3, 3003));
            transaction.Commit();
        }
        var payload = log.Transactions.Single().Changes.Single().Payload;
        var restored = DictionaryCodec().Decode(original, payload);
        Assert(payload[0] == 2 && restored.Count == 2 && !restored.ContainsKey(1) && restored.ContainsKey(2) && restored.ContainsKey(3), "Composition lost a whole-dictionary replacement");
    }
}
