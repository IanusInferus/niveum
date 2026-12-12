using System;
using System.Collections.Generic;
using System.Data;
using Krustallos;
using Database.Database;

namespace Database.Krustallos
{
    public class Provider : IDataAccessProvider
    {
        private readonly Dictionary<String, Lazy<KeyValuePair<Instance, KrustallosData>>> Instances = new Dictionary<String, Lazy<KeyValuePair<Instance, KrustallosData>>>();

        public Func<String, ITransactionLock, IDataAccess> GetConnectionFactory()
        {
            return Create;
        }

        private IDataAccess Create(String ConnectionString, ITransactionLock TransactionLock)
        {
            Lazy<KeyValuePair<Instance, KrustallosData>> LazyPair;
            lock (Instances)
            {
                if (!Instances.TryGetValue(ConnectionString, out LazyPair))
                {
                    LazyPair = new Lazy<KeyValuePair<Instance, KrustallosData>>(() => new KeyValuePair<Instance, KrustallosData>(new Instance(null, null), new KrustallosData(16)));
                    Instances.Add(ConnectionString, LazyPair);
                }
            }
            var Pair = LazyPair.Value;
            return new KrustallosDataAccess(Pair.Key, Pair.Value, IsolationLevel.Snapshot, TransactionLock);
        }

        public Func<Exception, Boolean> GetIsRetryable()
        {
            return ex => false;
        }
    }
}
