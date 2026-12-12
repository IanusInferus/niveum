using System;
using Microsoft.Data.Sqlite;
using Database.Database;

namespace Database.Sqlite
{
    public class Provider : IDataAccessProvider
    {
        // This provider has no background notifications; errors propagate to callers.
        public event Action<Exception> FatalError { add { } remove { } }
        public event Action<String> Warning { add { } remove { } }

        private SqliteDataAccessPool Inner = new SqliteDataAccessPool();

        public Func<String, ITransactionLock, IDataAccess> GetConnectionFactory()
        {
            return Inner.Create;
        }

        public Func<Exception, Boolean> GetIsRetryable()
        {
            return ex =>
            {
                var x = ex as SqliteException;
                return x != null && (x.SqliteErrorCode == 5 || x.SqliteErrorCode == 6);
            };
        }

        public void Dispose()
        {
        }
    }
}
