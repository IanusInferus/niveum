using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Krustallos
{
    public interface IChangeSerializerRegistry
    {
        bool Contains<T>(VersionedStore<T> Store);
        Byte[] Serialize<T>(VersionedStore<T> Store, T Value);
        T Deserialize<T>(VersionedStore<T> Store, T Value, Byte[] Payload);
    }

    public sealed class ChangeSerializerRegistry : IChangeSerializerRegistry
    {
        private sealed class Binding
        {
            public Func<Object, Byte[]> Write { get; set; }
            public Func<Object, Byte[], Object> Read { get; set; }
            public Func<ChangeRecord, Action> PreparePut { get; set; }
        }

        private readonly Object Gate = new Object();
        private readonly Dictionary<Object, Binding> Stores = new Dictionary<Object, Binding>();
        private readonly Dictionary<String, Binding> Paths = new Dictionary<String, Binding>(StringComparer.Ordinal);

        public void Register<T>(VersionedStore<T> Store, Func<T, Byte[]> Serialize, Func<T, Byte[], T> Deserialize)
        {
            if (Serialize == null || Deserialize == null)
            {
                throw new ArgumentNullException("Serializer");
            }
            lock (Gate)
            {
                if (Stores.ContainsKey(Store))
                {
                    return;
                }
                var Binding = new Binding
                {
                    Write = Value => Serialize((T)Value),
                    Read = (Value, Payload) => Deserialize((T)Value, Payload),
                    PreparePut = Change =>
                    {
                        if (Change.NumPartition != Store.NumPartition || Change.PartitionIndex < 0 || Change.PartitionIndex >= Store.NumPartition)
                        {
                            throw new InvalidDataException("LogPartitionLayoutMismatch");
                        }
                        var Partition = Store.GetPartition(Change.PartitionIndex);
                        var Value = Deserialize(Partition.GetLastVersionContent(), Change.Payload);
                        return () => Partition.PutVersion(new Version(0), Value);
                    }
                };
                Paths.Add(PathKey(Store.Path), Binding);
                Stores.Add(Store, Binding);
            }
        }

        private Binding GetBinding<T>(VersionedStore<T> Store)
        {
            lock (Gate)
            {
                Binding Binding;
                if (!Stores.TryGetValue(Store, out Binding))
                {
                    throw new InvalidOperationException("MissingStoreSerializer: " + String.Join("/", Store.Path));
                }
                return Binding;
            }
        }

        public bool Contains<T>(VersionedStore<T> Store)
        {
            lock (Gate)
            {
                return Stores.ContainsKey(Store);
            }
        }

        public Byte[] Serialize<T>(VersionedStore<T> Store, T Value)
        {
            return GetBinding(Store).Write(Value);
        }

        public T Deserialize<T>(VersionedStore<T> Store, T Value, Byte[] Payload)
        {
            return (T)GetBinding(Store).Read(Value, Payload);
        }

        private static String PathKey(String[] Path)
        {
            return String.Concat(Path.Select(p => p.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + p));
        }

        public void Apply(TransactionInfo Transaction)
        {
            var Actions = new List<Action>();
            var Seen = new HashSet<String>(StringComparer.Ordinal);
            foreach (var Change in Transaction.Changes)
            {
                var Key = PathKey(Change.Path);
                if (!Seen.Add(Key + "/" + Change.PartitionIndex))
                {
                    throw new InvalidDataException("DuplicateLogPartition");
                }
                Binding Binding;
                lock (Gate)
                {
                    if (!Paths.TryGetValue(Key, out Binding))
                    {
                        throw new InvalidDataException("UnknownLogStore: " + String.Join("/", Change.Path));
                    }
                }
                Actions.Add(Binding.PreparePut(Change));
            }
            foreach (var Apply in Actions)
            {
                Apply();
            }
        }
    }
}
