using System;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Krustallos;

public static partial class Program
{
    private static void InstancesUseSuppliedSerializerRegistries()
    {
        var store = new VersionedStore<int>(new string[]
        {
            "shared"
        }, () => 0);
        var a = new ChangeSerializerRegistry();
        var b = new ChangeSerializerRegistry();
        a.Register(store, BitConverter.GetBytes, (Current, Payload) => BitConverter.ToInt32(Payload, 0));
        b.Register(store, Value => BitConverter.GetBytes(Value + 10), (Current, Payload) => BitConverter.ToInt32(Payload, 0) - 10);
        var first = new Instance(null, a);
        var second = new Instance(null, b);
        Assert(ReferenceEquals(first.Registry, a) && ReferenceEquals(second.Registry, b), "Instance replaced the supplied registry");
        Assert(BitConverter.ToInt32(a.Serialize(store, 3), 0) == 3 && BitConverter.ToInt32(b.Serialize(store, 3), 0) == 13, "Store shared serializer state between instances");
        Assert(a.Deserialize(store, 0, a.Serialize(store, 3)) == 3 && b.Deserialize(store, 0, b.Serialize(store, 3)) == 3, "Typed functions did not round trip");
        Assert(typeof(VersionedStore<int>).GetProperty("LogCodec") == null, "Store still owns a codec");
    }

    private static void LoggedInstanceRequiresSerializerRegistry()
    {
        try
        {
            new Instance(new CaptureLog().Append, null);
            throw new Exception("Logged instance accepted a missing serializer registry");
        }
        catch (ArgumentNullException Error)
        {
            Assert(Error.ParamName == "Registry", "Wrong missing constructor argument");
        }
    }

    private static void SerializerRegistrationIsConcurrentAndIdempotent()
    {
        var log = new CaptureLog();
        var serializers = new ChangeSerializerRegistry();
        var store = Store("registered");
        Parallel.For(0, 1000, Index => Register(serializers, store));
        serializers.Register(store, Value => throw new Exception("Replaced existing serializer"), (Current, Payload) => throw new Exception("Replaced existing serializer"));
        var instance = new Instance(log.Append, serializers);
        Write(instance, store);
        var change = log.Transactions.Single().Changes.Single();
        Assert(BitConverter.ToInt32(change.Payload, 0) == 1, "Registration changed an existing binding");
        var restored = Store("registered");
        var target = new ChangeSerializerRegistry();
        Register(target, restored);
        target.Apply(log.Transactions.Single());
        Assert(CounterValue(restored.GetPartition(0).GetLastVersionContent()) == 1, "Supplied registry did not replay its typed function");
    }

    private static void SerializerRegistryRejectsAmbiguousPaths()
    {
        var registry = new ChangeSerializerRegistry();
        var first = Store("same");
        var second = Store("same");
        Register(registry, first);
        try
        {
            Register(registry, second);
            throw new Exception("Ambiguous path accepted");
        }
        catch (ArgumentException)
        {
        }
        Assert(registry.Contains(first) && !registry.Contains(second), "Failed registration changed registry");
    }
}
