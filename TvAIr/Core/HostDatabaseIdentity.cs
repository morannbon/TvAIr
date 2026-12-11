using Microsoft.Data.Sqlite;

namespace TvAIr.Core;

internal static class HostDatabaseIdentity
{
    public static string ReadOrCreate(SqliteConnection connection,SqliteTransaction transaction)
    {
        using var command=connection.CreateCommand();command.Transaction=transaction;
        command.CommandText="CREATE TABLE IF NOT EXISTS host_instance_identity (singleton INTEGER PRIMARY KEY CHECK(singleton=1), epoch TEXT NOT NULL);";
        command.ExecuteNonQuery();
        command.CommandText="INSERT OR IGNORE INTO host_instance_identity(singleton,epoch) VALUES(1,$epoch);";
        command.Parameters.AddWithValue("$epoch",Guid.NewGuid().ToString("D"));command.ExecuteNonQuery();
        command.CommandText="SELECT epoch FROM host_instance_identity WHERE singleton=1;";
        var epoch=command.ExecuteScalar() as string;
        if(!Guid.TryParseExact(epoch,"D",out _))throw new InvalidDataException("Host database identity is invalid.");
        return epoch!;
    }
}
