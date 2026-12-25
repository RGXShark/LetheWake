namespace LetheWake.Core.Translation;

public static class VerificationStateSqlWriter
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS verification_runs (
          history_id INTEGER PRIMARY KEY REFERENCES sync_run_history(id), outcome TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS verification_enabled (
          project TEXT, pipeline TEXT, mapping TEXT, target TEXT,
          PRIMARY KEY(project,pipeline,mapping,target));
        CREATE TABLE IF NOT EXISTS verification_intents (
          project TEXT, pipeline TEXT, mapping TEXT, target TEXT, label TEXT,
          data TEXT NOT NULL, deferred INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY(project,pipeline,mapping,target,label));
        """;

    private const string Scope = "project=$p AND pipeline=$id AND mapping=$map AND target=$target";
    private const string Open = "label IN (SELECT label FROM transfer_batches WHERE " + Scope + " AND open=1 AND temporary IS NULL)";
    public const string Enable = "INSERT OR IGNORE INTO verification_enabled VALUES($p,$id,$map,$target)";
    public const string Enabled = "SELECT 1 FROM verification_enabled WHERE " + Scope;
    public const string Insert = "INSERT INTO verification_intents(project,pipeline,mapping,target,label,data) VALUES($p,$id,$map,$target,$label,$data)";
    public const string Read = "SELECT data FROM verification_intents WHERE " + Scope + " AND deferred=0 AND " + Open;
    public const string Deferred = "SELECT data FROM verification_intents WHERE " + Scope + " AND deferred=1 ORDER BY rowid";
    public const string Defer = "UPDATE verification_intents SET deferred=1 WHERE " + Scope + " AND " + Open;
    public const string Done = "DELETE FROM verification_intents WHERE " + Scope + " AND deferred=0 AND " + Open;
    public const string Clear = "DELETE FROM verification_intents WHERE " + Scope + " AND deferred=1";
}
