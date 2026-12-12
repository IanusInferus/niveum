using System;
using Npgsql;
using Database.Database;

namespace Database.PostgreSql
{
    public class Provider : IDataAccessProvider
    {
        // This provider has no background notifications; errors propagate to callers.
        public event Action<Exception> FatalError { add { } remove { } }
        public event Action<String> Warning { add { } remove { } }

        private PostgreSqlDataAccessPool Inner = new PostgreSqlDataAccessPool();

        public Func<String, ITransactionLock, IDataAccess> GetConnectionFactory()
        {
            return Inner.Create;
        }

        public Func<Exception, Boolean> GetIsRetryable()
        {
            return ex =>
            {
                var x = ex as NpgsqlException;
                return x != null && x.IsTransient;
            };
        }

        public void Dispose()
        {
        }
    }
}
