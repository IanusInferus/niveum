using System;
using Database.Database;

namespace Database.Memory
{
    public class Provider : IDataAccessProvider
    {
        // This provider has no background notifications; errors propagate to callers.
        public event Action<Exception> FatalError { add { } remove { } }
        public event Action<String> Warning { add { } remove { } }

        private MemoryDataAccessPool Inner = new MemoryDataAccessPool();

        public Func<String, ITransactionLock, IDataAccess> GetConnectionFactory()
        {
            return (ConnectionString, TransactionLock) => Inner.Create(ConnectionString);
        }

        public Func<Exception, Boolean> GetIsRetryable()
        {
            return ex => false;
        }

        public void Dispose()
        {
        }
    }
}
