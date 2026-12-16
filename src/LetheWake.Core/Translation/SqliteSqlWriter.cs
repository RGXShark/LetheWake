namespace LetheWake.Core.Translation;

/// <summary>All state statements use fixed internal identifiers and bound values.</summary>
public static class SqliteSqlWriter
{
    public const string BusyTimeout = "PRAGMA busy_timeout = 60000;";

    public const string Schema = """
            CREATE TABLE IF NOT EXISTS sync_watermarks (
                project_name       TEXT NOT NULL,
                table_name         TEXT NOT NULL,
                last_update_time   TEXT NULL,
                last_sequence      INTEGER NULL,
                updated_at_utc     TEXT NOT NULL,
                schema_fingerprint TEXT NULL,
                PRIMARY KEY (project_name, table_name)
            );

            CREATE TABLE IF NOT EXISTS sync_run_history (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                table_name       TEXT NOT NULL,
                mode             TEXT NOT NULL,
                started_at_utc   TEXT NOT NULL,
                finished_at_utc  TEXT NOT NULL,
                rows_read        INTEGER NOT NULL,
                rows_loaded      INTEGER NOT NULL,
                batches_sent     INTEGER NOT NULL,
                bytes_sent       INTEGER NOT NULL,
                succeeded        INTEGER NOT NULL,
                error_message    TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS inspection_history (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                table_name       TEXT NOT NULL,
                from_day         TEXT NOT NULL,
                to_day           TEXT NOT NULL,
                checked_at_utc   TEXT NOT NULL,
                mismatch_count   INTEGER NOT NULL,
                healed_count     INTEGER NOT NULL,
                details_json     TEXT NOT NULL,
                succeeded        INTEGER NOT NULL,
                error_message    TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS wide_table_run_history (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                wide_table_name  TEXT NOT NULL,
                action           TEXT NOT NULL,
                started_at_utc   TEXT NOT NULL,
                finished_at_utc  TEXT NOT NULL,
                succeeded        INTEGER NOT NULL,
                message          TEXT NULL,
                error_message    TEXT NULL
            );
            """;

    public const string ReadLegacy = """
            SELECT last_update_time, last_sequence, updated_at_utc, schema_fingerprint
            FROM sync_watermarks
            WHERE project_name = $project AND table_name = $table
            """;

    public const string ReadLegacyList = """
            SELECT table_name, last_update_time, last_sequence, updated_at_utc, schema_fingerprint
            FROM sync_watermarks
            WHERE project_name = $project
            ORDER BY table_name
            """;

    public const string SyncHistory = """
              SELECT table_name, mode, started_at_utc, finished_at_utc, rows_read, rows_loaded, batches_sent, bytes_sent, succeeded, error_message,
                     x.rows_skipped, x.rows_emitted, x.decision_digest
              FROM sync_run_history h LEFT JOIN run_extensions x ON h.id=x.run_id
              ORDER BY id DESC
              LIMIT $limit
              """;

    public const string SyncHistoryAlternative = """
              SELECT table_name, mode, started_at_utc, finished_at_utc, rows_read, rows_loaded, batches_sent, bytes_sent, succeeded, error_message,
                     x.rows_skipped, x.rows_emitted, x.decision_digest
              FROM sync_run_history h LEFT JOIN run_extensions x ON h.id=x.run_id
              WHERE table_name = $table
              ORDER BY id DESC
              LIMIT $limit
              """;

    public const string InspectionHistory = """
              SELECT table_name, from_day, to_day, checked_at_utc, details_json, succeeded, error_message
              FROM inspection_history
              ORDER BY id DESC
              LIMIT $limit
              """;

    public const string InspectionHistoryAlternative = """
              SELECT table_name, from_day, to_day, checked_at_utc, details_json, succeeded, error_message
              FROM inspection_history
              WHERE table_name = $table
              ORDER BY id DESC
              LIMIT $limit
              """;

    public const string WriteLegacy = """
            INSERT INTO sync_watermarks
                (project_name, table_name, last_update_time, last_sequence, updated_at_utc, schema_fingerprint)
            VALUES
                ($project, $table, $lastUpdate, $lastSeq, $updatedAt, $fingerprint)
            ON CONFLICT (project_name, table_name)
            DO UPDATE SET
                last_update_time = excluded.last_update_time,
                last_sequence = excluded.last_sequence,
                updated_at_utc = excluded.updated_at_utc,
                schema_fingerprint = COALESCE(excluded.schema_fingerprint, sync_watermarks.schema_fingerprint)
            """;

    public const string WriteReport = """
            INSERT INTO sync_run_history
                (table_name, mode, started_at_utc, finished_at_utc, rows_read, rows_loaded, batches_sent, bytes_sent, succeeded, error_message)
            VALUES
                ($table, $mode, $start, $finish, $read, $loaded, $batches, $bytes, $ok, $err);
            INSERT INTO run_extensions(run_id, rows_skipped, rows_emitted, decision_digest)
            VALUES(last_insert_rowid(), $skipped, $emitted, $decision)
            """;

    public const string WriteInspection = """
            INSERT INTO inspection_history
                (table_name, from_day, to_day, checked_at_utc, mismatch_count, healed_count, details_json, succeeded, error_message)
            VALUES
                ($table, $fromDay, $toDay, $checkedAt, $mismatches, $healed, $details, $ok, $err)
            """;

    public const string WriteWideReport = """
            INSERT INTO wide_table_run_history
                (wide_table_name, action, started_at_utc, finished_at_utc, succeeded, message, error_message)
            VALUES
                ($name, $action, $start, $finish, $ok, $msg, $err)
            """;

    public const string WideHistory = """
              SELECT wide_table_name, action, started_at_utc, finished_at_utc, succeeded, message, error_message
              FROM wide_table_run_history
              WHERE wide_table_name = $name
              ORDER BY id DESC
              LIMIT $limit
              """;

    public const string WideHistoryAlternative = """
              SELECT wide_table_name, action, started_at_utc, finished_at_utc, succeeded, message, error_message
              FROM wide_table_run_history
              ORDER BY id DESC
              LIMIT $limit
              """;

    public const string Columns = "PRAGMA table_info(sync_watermarks);";
    public const string AddFingerprint = "ALTER TABLE sync_watermarks ADD COLUMN schema_fingerprint TEXT NULL;";

    public const string MigrationTables = "SELECT name FROM sqlite_master WHERE type='table'";
    public const string MigrationLegacy = "SELECT table_name, last_update_time, last_sequence FROM sync_watermarks WHERE project_name=$project";
    public const string MigrationPositions = """
        SELECT name, pipeline, mapping, checkpoint FROM pipeline_versions
        WHERE project=$project AND active=1 AND checkpoint IS NOT NULL
        """;
    public const string MigrationPending = "SELECT COUNT(*) FROM pending_operations WHERE project=$project AND open=1";
    public const string MigrationBatches = "SELECT COUNT(*) FROM transfer_batches WHERE project=$project AND open=1";

    public const string OpenInventory = """
        SELECT project, pipeline, mapping, target, label, 'batch', data
        FROM transfer_batches WHERE project=$project AND open=1
        UNION ALL
        SELECT project, pipeline, mapping, target, id, 'operation', data
        FROM pending_operations WHERE project=$project AND open=1
        ORDER BY 2, 3, 5
        """;

    public const string RecoverySchema = """
        CREATE TABLE IF NOT EXISTS run_extensions (
            run_id INTEGER PRIMARY KEY REFERENCES sync_run_history(id),
            rows_skipped INTEGER NOT NULL, rows_emitted INTEGER NOT NULL, decision_digest TEXT
        );

        CREATE TABLE IF NOT EXISTS pipeline_versions (
            project TEXT NOT NULL, pipeline TEXT NOT NULL, mapping TEXT NOT NULL,
            name TEXT NOT NULL, target TEXT NOT NULL, checkpoint TEXT, active INTEGER NOT NULL DEFAULT 0,
            cold_next TEXT, PRIMARY KEY(project, pipeline, mapping)
        );
        CREATE TABLE IF NOT EXISTS legacy_imports (
            project TEXT NOT NULL, name TEXT NOT NULL, pipeline TEXT NOT NULL, mapping TEXT NOT NULL,
            PRIMARY KEY(project, name)
        );
        CREATE TABLE IF NOT EXISTS transfer_batches (
            project TEXT NOT NULL, pipeline TEXT NOT NULL, mapping TEXT NOT NULL, target TEXT NOT NULL,
            label TEXT PRIMARY KEY, temporary TEXT, data TEXT NOT NULL, open INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS active_batches ON transfer_batches(project,pipeline,mapping) WHERE open=1;
        CREATE TABLE IF NOT EXISTS pending_operations (
            project TEXT NOT NULL, pipeline TEXT NOT NULL, mapping TEXT NOT NULL, target TEXT NOT NULL,
            id TEXT PRIMARY KEY, data TEXT NOT NULL, open INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS active_operations ON pending_operations(project,pipeline,mapping) WHERE open=1;
        CREATE TABLE IF NOT EXISTS verified_repairs (
            project TEXT NOT NULL, pipeline TEXT NOT NULL, mapping TEXT NOT NULL, target TEXT NOT NULL,
            day_number INTEGER NOT NULL, verified_utc_ticks INTEGER NOT NULL,
            PRIMARY KEY(project, pipeline, mapping, target, day_number)
        );
        CREATE INDEX IF NOT EXISTS recent_repairs ON verified_repairs(project, verified_utc_ticks DESC);
        """;

    public const string RepairForCommit = """
        SELECT data FROM pending_operations
        WHERE project=$p AND pipeline=$id AND mapping=$map AND target=$target AND id=$key AND open=1
        """;
    public const string WriteVerifiedRepair = """
        INSERT INTO verified_repairs(project,pipeline,mapping,target,day_number,verified_utc_ticks)
        VALUES($p,$id,$map,$target,$day,$ticks)
        ON CONFLICT(project,pipeline,mapping,target,day_number) DO UPDATE SET
            verified_utc_ticks=MAX(verified_repairs.verified_utc_ticks,excluded.verified_utc_ticks)
        """;
    public const string VerifiedRepairs = """
        SELECT pipeline,mapping,target,day_number,verified_utc_ticks FROM verified_repairs
        WHERE project=$project AND verified_utc_ticks >= $since
        ORDER BY verified_utc_ticks DESC LIMIT $limit
        """;

    public const string Checkpoint = """
        SELECT checkpoint FROM pipeline_versions
        WHERE project=$p AND pipeline=$id AND mapping=$map AND active=1
        """;
    public const string CheckpointByName = """
        SELECT checkpoint FROM pipeline_versions
        WHERE project=$p AND name=$name AND active=1 AND checkpoint IS NOT NULL
        """;
    public const string ActiveCheckpoints = """
        SELECT name, checkpoint FROM pipeline_versions
        WHERE project=$project AND active=1 AND checkpoint IS NOT NULL
        """;
    public const string CheckpointInventory = """
        SELECT name, pipeline, mapping FROM pipeline_versions
        WHERE project=$project AND active=1 AND checkpoint IS NOT NULL
        UNION ALL
        SELECT w.table_name, NULL, NULL FROM sync_watermarks w
        WHERE w.project_name=$project AND NOT EXISTS (
            SELECT 1 FROM legacy_imports i WHERE i.project=w.project_name AND i.name=w.table_name
        )
        ORDER BY 1
        """;
    public const string ImportLegacy = """
        INSERT INTO legacy_imports(project,name,pipeline,mapping) VALUES($p,$name,$id,$map)
        ON CONFLICT(project,name) DO NOTHING
        """;
    public const string WriteCheckpoint = """
        UPDATE pipeline_versions SET active=0
        WHERE project=$p AND (pipeline=$id OR name=$name) AND active=1;
        INSERT INTO pipeline_versions(project,pipeline,mapping,target,name,checkpoint,active)
        VALUES ($p,$id,$map,$target,$name,$data,1)
        ON CONFLICT(project,pipeline,mapping) DO UPDATE SET
            name=excluded.name,checkpoint=excluded.checkpoint,active=1;
        """;
    public const string OtherTargetMapping = """
        SELECT EXISTS (
            SELECT 1 FROM pipeline_versions WHERE target=$target AND checkpoint IS NOT NULL
            AND NOT(project=$p AND pipeline=$id AND mapping=$map)
        )
        """;
    public const string IncompatibleWork = """
        SELECT EXISTS(
          SELECT 1 FROM transfer_batches WHERE open=1
            AND (target=$target OR (project=$p AND pipeline=$id))
            AND NOT (project=$p AND pipeline=$id AND mapping=$map)
          UNION ALL
          SELECT 1 FROM pending_operations WHERE open=1
            AND (target=$target OR (project=$p AND pipeline=$id))
            AND NOT (project=$p AND pipeline=$id AND mapping=$map)
        )
        """;
    public const string OpenBatches = """
        SELECT data FROM transfer_batches WHERE project=$p AND pipeline=$id AND mapping=$map AND open=1 ORDER BY rowid
        """;
    public const string WriteBatch = """
        INSERT INTO transfer_batches(project,pipeline,mapping,target,label,temporary,data,open)
        VALUES($p,$id,$map,$target,$key,$temp,$data,$open)
        ON CONFLICT(label) DO UPDATE SET data=excluded.data,open=excluded.open
        WHERE project=$p AND pipeline=$id AND mapping=$map
        """;
    public const string CloseBatches = """
        UPDATE transfer_batches SET open=0
        WHERE project=$p AND pipeline=$id AND mapping=$map AND open=1 AND temporary IS $temp
        """;
    public const string Pending = """
        SELECT data FROM pending_operations WHERE project=$p AND pipeline=$id AND mapping=$map AND open=1 ORDER BY rowid
        """;
    public const string PendingById = """
        SELECT data FROM pending_operations WHERE project=$p AND pipeline=$id AND mapping=$map AND open=1 AND id=$key
        """;
    public const string WritePending = """
        INSERT INTO pending_operations(project,pipeline,mapping,target,id,data,open)
        VALUES($p,$id,$map,$target,$key,$data,$open)
        ON CONFLICT(id) DO UPDATE SET data=excluded.data,open=excluded.open
        WHERE project=$p AND pipeline=$id AND mapping=$map
        """;
    public const string FinishOperation = """
        UPDATE pending_operations SET open=0 WHERE project=$p AND pipeline=$id AND mapping=$map AND target=$target AND id=$key
        """;
    public const string ReadCursor = """
        SELECT cold_next FROM pipeline_versions WHERE project=$p AND pipeline=$id AND mapping=$map
        """;
    public const string WriteCursor = """
        INSERT INTO pipeline_versions(project,pipeline,mapping,target,name,cold_next)
        VALUES ($p,$id,$map,$target,$name,$next)
        ON CONFLICT(project,pipeline,mapping) DO UPDATE SET cold_next=excluded.cold_next
        """;
}
