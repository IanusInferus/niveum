using System;
using Database.Database;

namespace Database.SqlServer
{
    public class Provider : IDataAccessProvider
    {
        // This provider has no background notifications; errors propagate to callers.
        public event Action<Exception> FatalError { add { } remove { } }
        public event Action<String> Warning { add { } remove { } }

        private SqlServerDataAccessPool Inner = new SqlServerDataAccessPool();

        public Func<String, ITransactionLock, IDataAccess> GetConnectionFactory()
        {
            return Inner.Create;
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
