using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>Only isolated replica tables and their dedicated reader view can be written.</summary>
public static class ReplicaSqlWriter
{
    private static string ObjectName(string db, string name)
    {
        if (!name.StartsWith("lw5_", StringComparison.Ordinal))
            throw new InvalidOperationException("snapshot_invalid_target");
        return NameGuard.QuoteBacktick(db) + "." + NameGuard.QuoteBacktick(name);
    }

    private static string Columns(TableSyncConfig table) =>
        string.Join(", ", table.Columns.Select(c => NameGuard.QuoteBacktick(c)));

    public static SqlStatement Create(string db, TableSyncConfig table, TableSchema schema, bool singleReplica = false)
    {
        _ = ObjectName(db, table.TargetTable);
        var ddl = DorisSqlWriter.WriteCreateTableDdl(db, table, schema);
        // A collision must abort, never attach to a previous partially loaded table.
        const string prefix = "CREATE TABLE IF NOT EXISTS ";
        if (!ddl.StartsWith(prefix, StringComparison.Ordinal)) throw new InvalidOperationException("snapshot_invalid_ddl");
        var body = ddl[prefix.Length..];
        if (singleReplica)
        {
            const string properties = "PROPERTIES (";
            var offset = body.LastIndexOf(properties, StringComparison.Ordinal);
            if (offset < 0) throw new InvalidOperationException("snapshot_invalid_ddl");
            body = body.Insert(offset + properties.Length, "\"replication_num\"=\"1\",");
        }
        return new("CREATE TABLE " + body, []);
    }

    public static SqlStatement Copy(string db, TableSyncConfig table, string from) =>
        new($"INSERT INTO {ObjectName(db, table.TargetTable)} ({Columns(table)}) SELECT {Columns(table)} FROM {ObjectName(db, from)}", []);

    public static SqlStatement ReadStored(string db, TableSyncConfig table) =>
        new($"SELECT {VerificationSqlWriter.Projection(table)} FROM {ObjectName(db, table.TargetTable)}", []);

    public static SqlStatement Read(string db, TableSyncConfig table) =>
        new($"SELECT {Columns(table)} FROM {ObjectName(db, table.TargetTable)}", []);

    public static SqlStatement Publish(string db, string view, TableSyncConfig table, bool initial) =>
        new($"{(initial ? "CREATE" : "ALTER")} VIEW {ObjectName(db, view)} AS {Read(db, table).Sql}", []);

    public static SqlStatement Definition(string db, string view) =>
        new("SELECT VIEW_DEFINITION FROM information_schema.views WHERE TABLE_SCHEMA=@db AND TABLE_NAME=@view",
            [new SqlParam("db", NameGuard.ValidateIdentifier(db)), new SqlParam("view", NameGuard.ValidateIdentifier(view))]);
}
