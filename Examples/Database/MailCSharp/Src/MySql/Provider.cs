using System;
using MySql.Data.MySqlClient;
using Database.Database;

namespace Database.MySql
{
    public class Provider : IDataAccessProvider
    {
        // This provider has no background notifications; errors propagate to callers.
        public event Action<Exception> FatalError { add { } remove { } }
        public event Action<String> Warning { add { } remove { } }

        private MySqlDataAccessPool Inner = new MySqlDataAccessPool();

        public Func<String, ITransactionLock, IDataAccess> GetConnectionFactory()
        {
            return Inner.Create;
        }

        public Func<Exception, Boolean> GetIsRetryable()
        {
            return ex =>
            {
                if (ex is MySqlException)
                {
                    var x = (MySqlException)(ex);
                    var ErrorCode = (MySqlErrorCode)(x.ErrorCode);
                    if (ErrorCode == MySqlErrorCode.LockWaitTimeout) { return true; }
                    if (ErrorCode == MySqlErrorCode.LockDeadlock) { return true; }
                }
                return false;
            };
        }

        public void Dispose()
        {
        }
    }
}
