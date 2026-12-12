using System;
using System.Collections.Generic;
using System.Linq;
using System.Data;
using Firefly.Streaming;
using Krustallos;
using Database.Database;
using Version = Krustallos.Version;

namespace Database.Krustallos
{
    public class Provider : IDataAccessProvider
    {
        private KrustallosFileDataAccessPool Inner;

        public event Action<Exception> FatalError;
        public event Action<String> Warning;

        public Provider()
        {
            Inner = new KrustallosFileDataAccessPool();
            Inner.FatalError += Error => FatalError?.Invoke(Error);
            Inner.Warning += Message => Warning?.Invoke(Message);
        }

        public Func<String, ITransactionLock, IDataAccess> GetConnectionFactory()
        {
            return (ConnectionString, TransactionLock) => Inner.Create(ConnectionString, IsolationLevel.Snapshot, t => TransactionLock, 16);
        }

        public Func<Exception, Boolean> GetIsRetryable()
        {
            return ex => false;
        }

        public void Dispose()
        {
            if (Inner != null)
            {
                Inner.Dispose();
                Inner = null;
            }
        }
    }

    public class KrustallosFileDataAccessPool : IDisposable
    {
        public event Action<Exception> FatalError;
        public event Action<String> Warning;

        private sealed class InstanceInfo
        {
            public KrustallosData Data { get; }
            public StorageManager Storage { get; }

            public InstanceInfo(String ConnectionString, IsolationLevel IsolationLevel, int NumPartition, Action<Exception> FatalError, Action<String> Warning)
            {
                Data = new KrustallosData(NumPartition);
                var Registry = new ChangeSerializerRegistry();
                KrustallosDataSerializerRegister.RegisterSerializers(Registry, Data);
                Byte[] Schema = null;
                Storage = new StorageManager(ConnectionString, Registry,
                    (Instance, FilePath) =>
                    {
                        // Loading precedes callers, so no application lock is needed.
                        using (var da = new KrustallosDataAccess(Instance, Data, IsolationLevel, (ITransactionLock)null))
                        {
                            Schema = da.Load(FilePath);
                        }
                    },
                    Instance => new DataSnapshot(Instance, Data, Schema), FatalError, Warning);
            }
        }

        private sealed class DataSnapshot : IDataSnapshot
        {
            private readonly KrustallosDataAccess DataAccess;
            private readonly Byte[] Schema;

            public Version ReaderVersion { get; }
            public IDictionary<IVersionedPartition, Optional<Version>> Versions { get; }

            public DataSnapshot(Instance Instance, KrustallosData Data, Byte[] Schema)
            {
                this.Schema = Schema;
                // Immutable states are pinned by MVCC; no application lock is needed.
                DataAccess = new KrustallosDataAccess(Instance, Data, IsolationLevel.Snapshot, (ITransactionLock)null);
                var Initialized = false;
                try
                {
                    Versions = DataAccess.CaptureSnapshotVersions();
                    ReaderVersion = DataAccess.GetReaderVersion();
                    Initialized = true;
                }
                finally
                {
                    if (!Initialized)
                    {
                        DataAccess.Dispose();
                    }
                }
            }

            public Tuple<UInt64, UInt64> Save(IWritableSeekableStream Stream)
            {
                return DataAccess.Save(Stream, Schema);
            }

            public void Dispose()
            {
                DataAccess.Dispose();
            }
        }

        private readonly Dictionary<String, Lazy<InstanceInfo>> Instances = new Dictionary<String, Lazy<InstanceInfo>>();
        private bool Closed;

        public IDataAccess Create(String ConnectionString, IsolationLevel IsolationLevel, Func<Transaction, ITransactionLock> TransactionLockFactory, int NumPartition)
        {
            Lazy<InstanceInfo> LazyInstance;
            lock (Instances)
            {
                if (Closed)
                {
                    throw new ObjectDisposedException("KrustallosFileDataAccessPool");
                }
                if (!Instances.TryGetValue(ConnectionString, out LazyInstance))
                {
                    LazyInstance = new Lazy<InstanceInfo>(() => new InstanceInfo(ConnectionString, IsolationLevel, NumPartition, Error => FatalError?.Invoke(Error), Message => Warning?.Invoke(Message)));
                    Instances.Add(ConnectionString, LazyInstance);
                }
            }
            var Info = LazyInstance.Value;
            Info.Storage.CheckHealthy();
            return new KrustallosDataAccess(Info.Storage.Instance, Info.Data, IsolationLevel, TransactionLockFactory);
        }

        public void SaveAll()
        {
            Lazy<InstanceInfo>[] CurrentInstances;
            lock (Instances)
            {
                CurrentInstances = Instances.Values.ToArray();
            }
            foreach (var Entry in CurrentInstances)
            {
                Entry.Value.Storage.Save();
            }
        }

        public void Dispose()
        {
            Lazy<InstanceInfo>[] CurrentInstances;
            lock (Instances)
            {
                if (Closed)
                {
                    return;
                }
                Closed = true;
                CurrentInstances = Instances.Values.ToArray();
            }
            foreach (var Entry in CurrentInstances)
            {
                Entry.Value.Storage.Dispose();
            }
        }
    }
}
