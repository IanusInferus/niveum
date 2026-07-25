using System;
using System.Collections.Generic;
using Database.Database;
using String = System.String;
using Int = System.Int32;

namespace Database.Sqlite
{
    public partial class SqliteDataAccess : IDataAccess
    {
        public List<String> FromMailAttachmentSelectManyForNameById(Int64 Id)
        {
            var cmd = CreateTextCommand();
            cmd.CommandText = @"SELECT ""name"" FROM ""mailattachments"" WHERE ""id"" = @id";
            Add(cmd, "id", Id);
            var l = new List<String>();
            using (var dr = cmd.ExecuteReader())
            {
                while (dr.Read())
                {
                    l.Add(GetString(dr, "name"));
                }
            }
            return l;
        }
    }
}
