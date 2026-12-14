using Microsoft.Data.Sqlite;

namespace LetheWake.Tests;

internal static class TestDatabase
{
    // These fixtures run in parallel. Clearing ALL pools can invalidate another fixture's
    // native handle between OpenAsync and BeginTransaction, even on a different database.
    public static void Release(string file, bool source = false)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(file),
            Mode = SqliteOpenMode.ReadWriteCreate
        };
        if (!source) options.Cache = SqliteCacheMode.Private;
        using var connection = new SqliteConnection(options.ToString());
        SqliteConnection.ClearPool(connection);
    }
}
