using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krustallos;
using Version = Krustallos.Version;

public static partial class Program
{
    private static void Assert(bool Condition, string Message)
    {
        if (!Condition)
        {
            throw new Exception(Message);
        }
    }

    private static IImmutableSortedDictionary<string, int> CounterState(int Value)
    {
        return new ImmutableSortedDictionary<string, int>().Add("Value", Value);
    }

    private static int CounterValue(IImmutableSortedDictionary<string, int> Values)
    {
        return Values.TryGetValue("Value").Value;
    }

    private static IImmutableSortedDictionary<string, int> SetCounter(IImmutableSortedDictionary<string, int> Values, int Value)
    {
        return Values.SetItem("Value", Value);
    }

    private static VersionedStore<IImmutableSortedDictionary<string, int>> Store(string Name, int Partitions = 1)
    {
        return new VersionedStore<IImmutableSortedDictionary<string, int>>(new string[]
        {
            Name
        }, () => CounterState(0), Partitions);
    }

    private static void Write(Instance Instance, params VersionedStore<IImmutableSortedDictionary<string, int>>[] Stores)
    {
        using (var t = new Transaction(Instance, IsolationLevel.Snapshot))
        {
            foreach (var s in Stores)
            {
                t.UpdateVersioned(s, 0, v => SetCounter(v, CounterValue(v) + 1));
            }
            t.Commit();
        }
    }

    private static void PendingWriterIsExcludedEvenWhenItsVersionIsOlder()
    {
        var instance = new Instance(null, null);
        var a = Store("a");
        var b = Store("b");
        Write(instance, a, b);
        using (var entered = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            var writer = Task.Run(() =>
            {
                using (var t = new Transaction(instance, IsolationLevel.Snapshot))
                {
                    var calls = 0;
                    t.UpdateVersioned(a, 0, v =>
                    {
                        if (Interlocked.Increment(ref calls) == 2)
                        {
                            entered.Set();
                            if (!release.Wait(TimeSpan.FromSeconds(10)))
                            {
                                throw new TimeoutException();
                            }
                        }
                        return SetCounter(v, CounterValue(v) + 1);
                    });
                    t.Commit();
                }
            });
            try
            {
                Assert(entered.Wait(TimeSpan.FromSeconds(10)), "Writer did not enter commit");
                Write(instance, b);
                using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
                {
                    var r = snapshot.GetReaderVersion();
                    var pending = snapshot.GetPendingWriterVersions();
                    Assert(pending.Count == 1, "Expected one pending writer");
                    Assert(pending.First().Key < r, "Writer versions should commit out of order");
                    Assert(snapshot.CheckReaderVersioned(a, 0, v => CounterValue(v)) == 1, "Pending writer leaked into snapshot");
                    Assert(snapshot.CheckReaderVersioned(b, 0, v => CounterValue(v)) == 2, "Committed writer missing");
                    release.Set();
                    writer.GetAwaiter().GetResult();
                    Assert(snapshot.CheckReaderVersioned(a, 0, v => CounterValue(v)) == 1, "Pinned snapshot changed after commit");
                }
            }
            finally
            {
                release.Set();
                writer.GetAwaiter().GetResult();
            }
        }
    }

    private static void MultiPartitionTransactionIsEntirelyBeforeOrAfterSnapshot()
    {
        var instance = new Instance(null, null);
        var a = Store("a");
        var b = Store("b");
        Write(instance, a, b);
        using (var snapshot = new Transaction(instance, IsolationLevel.Snapshot))
        {
            var r = snapshot.GetReaderVersion();
            var pending = snapshot.GetPendingWriterVersions();
            var av = a.GetPartition(0).TryGetLastVersion().Value.Key;
            var bv = b.GetPartition(0).TryGetLastVersion().Value.Key;
            Assert(av == bv && av <= r, "Initial transaction was partial");
            Write(instance, a, b);
            var writer = a.GetPartition(0).TryGetLastVersion().Value.Key;
            Assert(writer > av && writer > bv, "Transaction must be absent from both snapshot partitions");
            Assert(snapshot.CheckReaderVersioned(a, 0, v => CounterValue(v)) == 1, "Snapshot a changed");
            Assert(snapshot.CheckReaderVersioned(b, 0, v => CounterValue(v)) == 1, "Snapshot b changed");
        }
    }

    private static void CommitTransformsLatestStateRatherThanReaderState()
    {
        var instance = new Instance(null, null);
        var s = Store("s");
        using (var t = new Transaction(instance, IsolationLevel.Snapshot))
        {
            t.UpdateVersioned(s, 0, v => SetCounter(v, CounterValue(v) + 10));
            Write(instance, s);
            t.Commit();
        }
        Assert(CounterValue(s.GetPartition(0).GetLastVersionContent()) == 11, "Changes must be captured during commit");
    }

    private static void FailedTransactionRemovesAllTentativePartitionVersions()
    {
        var instance = new Instance(null, null);
        var a = Store("a");
        var b = Store("b");
        Write(instance, a, b);
        var old = a.GetPartition(0).TryGetLastVersion().Value.Key;
        using (var t = new Transaction(instance, IsolationLevel.Snapshot))
        {
            t.UpdateVersioned(a, 0, v => SetCounter(v, CounterValue(v) + 1));
            var calls = 0;
            t.UpdateVersioned(b, 0, v =>
            {
                calls += 1;
                return calls == 1 ? SetCounter(v, CounterValue(v) + 1) : throw new ApplicationException("rollback");
            });
            try
            {
                t.Commit();
                throw new Exception("Expected failure");
            }
            catch (ApplicationException)
            {

            }
        }
        Assert(a.GetPartition(0).TryGetLastVersion().Value.Key == old, "Failed a version remains");
        Assert(b.GetPartition(0).TryGetLastVersion().Value.Key == old, "Failed b version remains");
        Write(instance, a, b);
    }

    private static void VersionHistoryIsNotTransactionMembership()
    {
        var instance = new Instance(null, null);
        var s = Store("s");
        Write(instance, s);
        var first = s.GetPartition(0).TryGetLastVersion().Value.Key;
        for (var k = 0; k < 10; k += 1)
        {
            Write(instance, s);
        }
        Assert(CounterValue(s.GetPartition(0).GetVersionContent(first)) == 0, "Expected old version to have been collected");
        Assert(first < s.GetPartition(0).TryGetLastVersion().Value.Key, "Partition frontier still includes the old transaction");
    }

    private static void UnsafeVersionDistanceFails()
    {
        try
        {
            var ignored = new Version(Version.WindowSize) > new Version(0);
            throw new Exception("Unsafe comparison was accepted: " + ignored);
        }
        catch (InvalidOperationException)
        {

        }
    }

    private static int Main(string[] Args)
    {
        if (Args.Length > 0)
        {
            return RunChild(Args);
        }
        var tests = new Action[]
        {
            PendingWriterIsExcludedEvenWhenItsVersionIsOlder,
            MultiPartitionTransactionIsEntirelyBeforeOrAfterSnapshot,
            CommitTransformsLatestStateRatherThanReaderState,
            FailedTransactionRemovesAllTentativePartitionVersions,
            VersionHistoryIsNotTransactionMembership,
            UnsafeVersionDistanceFails
        };
        foreach (var test in tests.Concat(ComposedUpdateTests()).Concat(BinlogTests()).Concat(TrackingDictionaryTests()).Concat(ExampleTests()))
        {
            test();
            Console.WriteLine("PASS " + test.Method.Name);
        }
        return 0;
    }
}
