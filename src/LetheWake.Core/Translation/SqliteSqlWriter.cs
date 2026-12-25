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
                     x.rows_skipped, x.rows_emitted, x.decision_digest, v.outcome
              FROM sync_run_history h LEFT JOIN run_extensions x ON h.id=x.run_id
              LEFT JOIN verification_runs v ON h.id=v.history_id
              ORDER BY id DESC
              LIMIT $limit
              """;

    public const string SyncHistoryAlternative = """
              SELECT table_name, mode, started_at_utc, finished_at_utc, rows_read, rows_loaded, batches_sent, bytes_sent, succeeded, error_message,
                     x.rows_skipped, x.rows_emitted, x.decision_digest, v.outcome
              FROM sync_run_history h LEFT JOIN run_extensions x ON h.id=x.run_id
              LEFT JOIN verification_runs v ON h.id=v.history_id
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
            VALUES(last_insert_rowid(), $skipped, $emitted, $decision);
            INSERT INTO verification_runs(history_id, outcome) SELECT last_insert_rowid(), $verification WHERE $verification IS NOT NULL;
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
            label TEXT NOT NULL, temporary TEXT, data TEXT NOT NULL, open INTEGER NOT NULL,
            PRIMARY KEY(project, pipeline, mapping, target, label)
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
        ON CONFLICT(project,pipeline,mapping,target,label) DO UPDATE SET data=excluded.data,open=excluded.open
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

    // ---------------------------------------------------------------------------------------------
    // W1-02 (A): versioned batch evidence. These statements never run without the owning write gate
    // and an IMMEDIATE SQLite transaction. The legacy tables above are otherwise untouched.
    // ---------------------------------------------------------------------------------------------

    public const string EvidenceSchema = """
            CREATE TABLE IF NOT EXISTS batch_evidence_schema (
                id              INTEGER PRIMARY KEY CHECK (id = 1),
                version         INTEGER NOT NULL,
                applied_at_utc  TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS batch_evidence (
                seq                INTEGER PRIMARY KEY AUTOINCREMENT,
                project            TEXT NOT NULL,
                pipeline           TEXT NOT NULL,
                mapping            TEXT NOT NULL,
                target             TEXT NOT NULL,
                label              TEXT NOT NULL,
                attempt            INTEGER NOT NULL,
                digest             TEXT NOT NULL,
                versioned          INTEGER NOT NULL CHECK (versioned IN (0, 1)),
                stream_version     INTEGER NULL,
                idempotency_key    TEXT NULL,
                evidence_json      TEXT NOT NULL,
                batch_json         TEXT NULL,
                committed_at_utc   TEXT NULL,
                appended_at_utc    TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS batch_evidence_by_label
                ON batch_evidence(project, pipeline, label, seq);
            CREATE INDEX IF NOT EXISTS batch_evidence_by_pipeline
                ON batch_evidence(project, pipeline, seq);
            CREATE INDEX IF NOT EXISTS batch_evidence_by_stream
                ON batch_evidence(project, pipeline, mapping, target, label, versioned, seq);
            CREATE UNIQUE INDEX IF NOT EXISTS batch_evidence_version_unique
                ON batch_evidence(project, pipeline, mapping, target, label, stream_version)
                WHERE versioned = 1;

            CREATE TABLE IF NOT EXISTS batch_evidence_streams (
                project            TEXT NOT NULL,
                pipeline           TEXT NOT NULL,
                mapping            TEXT NOT NULL,
                target             TEXT NOT NULL,
                label              TEXT NOT NULL,
                version            INTEGER NOT NULL CHECK (version >= 1),
                evidence_seq       INTEGER NOT NULL,
                committed_at_utc   TEXT NOT NULL,
                PRIMARY KEY (project, pipeline, mapping, target, label)
            );

            CREATE TABLE IF NOT EXISTS batch_evidence_idempotency (
                project           TEXT NOT NULL,
                pipeline          TEXT NOT NULL,
                mapping           TEXT NOT NULL,
                target            TEXT NOT NULL,
                label             TEXT NOT NULL,
                idempotency_key   TEXT NOT NULL,
                content_hash      TEXT NOT NULL,
                applied_version   INTEGER NOT NULL,
                created_at_utc    TEXT NOT NULL,
                PRIMARY KEY (project, pipeline, mapping, target, label, idempotency_key)
            );
            """;

    public const string EvidenceAppendOnlyTriggers = """
            CREATE TRIGGER IF NOT EXISTS batch_evidence_reject_update
            BEFORE UPDATE ON batch_evidence
            BEGIN
                SELECT RAISE(ABORT, 'batch_evidence_append_only');
            END;

            CREATE TRIGGER IF NOT EXISTS batch_evidence_reject_delete
            BEFORE DELETE ON batch_evidence
            BEGIN
                SELECT RAISE(ABORT, 'batch_evidence_append_only');
            END;

            CREATE TRIGGER IF NOT EXISTS batch_evidence_idempotency_reject_update
            BEFORE UPDATE ON batch_evidence_idempotency
            BEGIN
                SELECT RAISE(ABORT, 'batch_evidence_idempotency_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS batch_evidence_idempotency_reject_delete
            BEFORE DELETE ON batch_evidence_idempotency
            BEGIN
                SELECT RAISE(ABORT, 'batch_evidence_idempotency_immutable');
            END;

            CREATE TRIGGER IF NOT EXISTS batch_evidence_streams_reject_delete
            BEFORE DELETE ON batch_evidence_streams
            BEGIN
                SELECT RAISE(ABORT, 'batch_evidence_streams_not_deletable');
            END;
            """;

    // Tables the v1.0.0 host writes. Every INSERT/UPDATE/DELETE on them is fenced by a trigger that
    // calls a SQLite function only the W1 connection registers. An older host (or any writer that
    // does not explicitly authorize itself) fails the statement and rolls its transaction back.
    public static readonly string[] EvidenceFenceTables =
    [
        "sync_watermarks", "sync_run_history", "run_extensions", "inspection_history",
        "wide_table_run_history", "pipeline_versions", "legacy_imports", "transfer_batches",
        "pending_operations", "verified_repairs"
    ];

    public const string WriteFenceFunction = "lw_w1_write_authorized";

    public const string EvidenceFenceTriggerTemplate = """
            CREATE TRIGGER IF NOT EXISTS lw_w1_fence_{0}_{1}
            BEFORE {2} ON {0}
            WHEN lw_w1_write_authorized() IS NOT 1
            BEGIN
                SELECT RAISE(ABORT, 'lethewake_w1_write_fence');
            END;
            """;

    public const string EvidenceSchemaObjects = "SELECT type, name FROM sqlite_master";
    public const string EvidenceSchemaVersion = "SELECT version FROM batch_evidence_schema WHERE id = 1";
    public const string EvidenceWriteSchemaVersion =
        "INSERT INTO batch_evidence_schema(id, version, applied_at_utc) VALUES(1, 1, $applied)";
    public const string EvidenceReadUserVersion = "PRAGMA user_version;";
    public const string EvidenceWriteUserVersion = "PRAGMA user_version = 1;";
    public const string EvidenceBatchesTriggerCount =
        "SELECT COUNT(*) FROM sqlite_master WHERE type = 'trigger' AND tbl_name = 'transfer_batches'";
    public const string EvidenceBatchesIndexes =
        "SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = 'transfer_batches'";
    public const string EvidenceBatchesTableInfo = "PRAGMA table_info(transfer_batches);";

    // One-time, transactional rebuild of the v1.0.0 transfer_batches primary key `label` into the
    // stream-scoped key (project, pipeline, mapping, target, label), preserving every existing row.
    public const string EvidenceCreateBatchesRebuild = """
            CREATE TABLE transfer_batches_w1_migration (
                project TEXT NOT NULL, pipeline TEXT NOT NULL, mapping TEXT NOT NULL, target TEXT NOT NULL,
                label TEXT NOT NULL, temporary TEXT, data TEXT NOT NULL, open INTEGER NOT NULL,
                PRIMARY KEY(project, pipeline, mapping, target, label)
            )
            """;
    public const string EvidenceCopyBatchesRebuild = """
            INSERT INTO transfer_batches_w1_migration(project,pipeline,mapping,target,label,temporary,data,open)
            SELECT COALESCE(project, ''), COALESCE(pipeline, ''), COALESCE(mapping, ''), COALESCE(target, ''),
                   COALESCE(label, ''), temporary, COALESCE(data, ''), COALESCE(open, 0)
            FROM transfer_batches
            """;
    public const string EvidenceDropOldBatches = "DROP TABLE transfer_batches";
    public const string EvidenceRenameBatchesRebuild =
        "ALTER TABLE transfer_batches_w1_migration RENAME TO transfer_batches";
    public const string EvidenceActiveBatchesIndex =
        "CREATE INDEX IF NOT EXISTS active_batches ON transfer_batches(project,pipeline,mapping) WHERE open=1";

    public const string EvidenceInsertVersioned = """
            INSERT INTO batch_evidence
                (project, pipeline, mapping, target, label, attempt, digest, versioned, stream_version,
                 idempotency_key, evidence_json, batch_json, committed_at_utc, appended_at_utc)
            VALUES
                ($project, $pipeline, $mapping, $target, $label, $attempt, $digest, 1, $version,
                 $key, $evidence, $batch, $committed, $appended)
            """;
    public const string EvidenceInsertLegacy = """
            INSERT INTO batch_evidence
                (project, pipeline, mapping, target, label, attempt, digest, versioned,
                 evidence_json, appended_at_utc)
            VALUES
                ($project, $pipeline, $mapping, $target, $label, $attempt, $digest, 0, $evidence, $appended)
            """;
    public const string EvidenceLastRowId = "SELECT last_insert_rowid();";
    public const string EvidenceReadVersion = """
            SELECT version FROM batch_evidence_streams
            WHERE project = $project AND pipeline = $pipeline AND mapping = $mapping
              AND target = $target AND label = $label
            """;
    public const string EvidenceReadState = """
            SELECT s.version, s.committed_at_utc, e.evidence_json, e.batch_json
            FROM batch_evidence_streams s
            JOIN batch_evidence e ON e.seq = s.evidence_seq
            WHERE s.project = $project AND s.pipeline = $pipeline AND s.mapping = $mapping
              AND s.target = $target AND s.label = $label
            """;
    public const string EvidenceReadIdempotency = """
            SELECT content_hash, applied_version FROM batch_evidence_idempotency
            WHERE project = $project AND pipeline = $pipeline AND mapping = $mapping
              AND target = $target AND label = $label AND idempotency_key = $key
            """;
    public const string EvidenceWriteIdempotency = """
            INSERT INTO batch_evidence_idempotency
                (project, pipeline, mapping, target, label, idempotency_key, content_hash,
                 applied_version, created_at_utc)
            VALUES ($project, $pipeline, $mapping, $target, $label, $key, $hash, $version, $created)
            """;
    public const string EvidenceWriteStream = """
            INSERT INTO batch_evidence_streams
                (project, pipeline, mapping, target, label, version, evidence_seq, committed_at_utc)
            VALUES ($project, $pipeline, $mapping, $target, $label, $version, $seq, $committed)
            ON CONFLICT(project, pipeline, mapping, target, label) DO UPDATE SET
                version = excluded.version,
                evidence_seq = excluded.evidence_seq,
                committed_at_utc = excluded.committed_at_utc
            """;
    public const string EvidenceQuery = """
            SELECT evidence_json FROM batch_evidence
            WHERE versioned = $versioned AND project = $project AND pipeline = $pipeline
              AND mapping = $mapping AND target = $target AND label = $label
              AND ($attempt IS NULL OR attempt = $attempt)
              AND ($digest IS NULL OR digest = $digest)
            ORDER BY seq
            """;
    public const string EvidenceByLabel = """
            SELECT evidence_json FROM batch_evidence
            WHERE project = $project AND pipeline = $pipeline AND label = $label
            ORDER BY seq
            """;
    public const string EvidenceByPipeline = """
            SELECT evidence_json FROM batch_evidence
            WHERE project = $project AND pipeline = $pipeline
            ORDER BY seq
            """;

    // ---------------------------------------------------------------------------------------------
    // W1-FIX-02: durable progress of a budgeted recovery scan round. Created lazily and idempotently
    // (never inside the v1 InitializeAsync transaction), so an existing database, its migration and
    // its write fence are untouched until the first bounded scan actually needs to persist progress.
    // ---------------------------------------------------------------------------------------------

    public const string RecoveryScanSchema = """
            CREATE TABLE IF NOT EXISTS recovery_scan_state (
                project        TEXT NOT NULL,
                pipeline       TEXT NOT NULL,
                mapping        TEXT NOT NULL,
                target         TEXT NOT NULL,
                name           TEXT NOT NULL,
                state_json     TEXT NOT NULL,
                updated_at_utc TEXT NOT NULL,
                PRIMARY KEY (project, pipeline, mapping, target, name)
            );

            CREATE TRIGGER IF NOT EXISTS lw_w1_fence_recovery_scan_state_insert
            BEFORE INSERT ON recovery_scan_state
            WHEN lw_w1_write_authorized() IS NOT 1
            BEGIN
                SELECT RAISE(ABORT, 'lethewake_w1_write_fence');
            END;

            CREATE TRIGGER IF NOT EXISTS lw_w1_fence_recovery_scan_state_update
            BEFORE UPDATE ON recovery_scan_state
            WHEN lw_w1_write_authorized() IS NOT 1
            BEGIN
                SELECT RAISE(ABORT, 'lethewake_w1_write_fence');
            END;

            CREATE TRIGGER IF NOT EXISTS lw_w1_fence_recovery_scan_state_delete
            BEFORE DELETE ON recovery_scan_state
            WHEN lw_w1_write_authorized() IS NOT 1
            BEGIN
                SELECT RAISE(ABORT, 'lethewake_w1_write_fence');
            END;
            """;

    public const string RecoveryScanTableExists =
        "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'recovery_scan_state'";
    public const string RecoveryScanRead = """
            SELECT state_json FROM recovery_scan_state
            WHERE project=$p AND pipeline=$id AND mapping=$map AND target=$target AND name=$name
            """;
    public const string RecoveryScanWrite = """
            INSERT INTO recovery_scan_state(project, pipeline, mapping, target, name, state_json, updated_at_utc)
            VALUES($p,$id,$map,$target,$name,$data,$updated)
            ON CONFLICT(project, pipeline, mapping, target, name) DO UPDATE SET
                state_json=excluded.state_json, updated_at_utc=excluded.updated_at_utc
            """;
    public const string RecoveryScanDelete = """
            DELETE FROM recovery_scan_state
            WHERE project=$p AND pipeline=$id AND mapping=$map AND target=$target AND name=$name
            """;

    // ---------------------------------------------------------------------------------------------
    // W3-03 (R): read-only project batch inventory, exact stream read-back, single-use approval
    // application and append-only recovery audit. The audit table is created lazily so an existing
    // SQLite database and its W1 evidence migration/fence are never touched by the review reads.
    // ---------------------------------------------------------------------------------------------

    public const string RecoveryReviewOpenBatches = """
            SELECT pipeline, mapping, target, label, data
            FROM transfer_batches
            WHERE project=$project AND open=1
            ORDER BY rowid
            """;
    public const string RecoveryReviewOpenBatch = """
            SELECT data
            FROM transfer_batches
            WHERE project=$project AND pipeline=$pipeline AND mapping=$mapping
              AND target=$target AND label=$label AND open=1
            """;
    public const string RecoveryReviewOpenPending = """
            SELECT pipeline, mapping, target, data
            FROM pending_operations
            WHERE project=$project AND open=1
            ORDER BY rowid
            """;
    public const string RecoveryReviewTableExists =
        "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";

    public const string RecoveryReviewAuditSchema = """
            CREATE TABLE IF NOT EXISTS recovery_audit_log (
                audit_id         TEXT PRIMARY KEY,
                occurred_at_utc  TEXT NOT NULL,
                project          TEXT NOT NULL,
                pipeline         TEXT NOT NULL,
                mapping          TEXT NOT NULL,
                target           TEXT NOT NULL,
                action           TEXT NOT NULL,
                outcome          TEXT NOT NULL,
                label            TEXT NULL,
                operator_id      TEXT NULL,
                config_version   TEXT NULL,
                evidence_version TEXT NULL,
                reason_code      TEXT NULL,
                detail           TEXT NULL,
                format_version   INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS recovery_audit_by_project
                ON recovery_audit_log(project, occurred_at_utc DESC, audit_id DESC);
            CREATE INDEX IF NOT EXISTS recovery_audit_by_label
                ON recovery_audit_log(project, label, occurred_at_utc DESC, audit_id DESC);
            CREATE INDEX IF NOT EXISTS recovery_audit_by_pipeline
                ON recovery_audit_log(project, pipeline, occurred_at_utc DESC, audit_id DESC);
            CREATE TRIGGER IF NOT EXISTS recovery_audit_reject_update
            BEFORE UPDATE ON recovery_audit_log
            BEGIN
                SELECT RAISE(ABORT, 'recovery_audit_append_only');
            END;
            CREATE TRIGGER IF NOT EXISTS recovery_audit_reject_delete
            BEFORE DELETE ON recovery_audit_log
            BEGIN
                SELECT RAISE(ABORT, 'recovery_audit_append_only');
            END;
            """;
    public const string RecoveryReviewAuditInsert = """
            INSERT INTO recovery_audit_log
                (audit_id, occurred_at_utc, project, pipeline, mapping, target, action, outcome,
                 label, operator_id, config_version, evidence_version, reason_code, detail, format_version)
            VALUES
                ($auditId, $occurredAt, $project, $pipeline, $mapping, $target, $action, $outcome,
                 $label, $operator, $configVersion, $evidenceVersion, $reasonCode, $detail, $format)
            """;
    public const string RecoveryReviewAuditProject = """
            SELECT audit_id, occurred_at_utc, project, pipeline, mapping, target, action, outcome,
                   label, operator_id, config_version, evidence_version, reason_code, detail, format_version
            FROM recovery_audit_log
            WHERE project=$project
            ORDER BY occurred_at_utc DESC, audit_id DESC
            LIMIT $limit
            """;
    public const string RecoveryReviewAuditLabel = """
            SELECT audit_id, occurred_at_utc, project, pipeline, mapping, target, action, outcome,
                   label, operator_id, config_version, evidence_version, reason_code, detail, format_version
            FROM recovery_audit_log
            WHERE project=$project AND label=$label
            ORDER BY occurred_at_utc DESC, audit_id DESC
            LIMIT $limit
            """;
    public const string RecoveryReviewAuditPipeline = """
            SELECT audit_id, occurred_at_utc, project, pipeline, mapping, target, action, outcome,
                   label, operator_id, config_version, evidence_version, reason_code, detail, format_version
            FROM recovery_audit_log
            WHERE project=$project AND pipeline=$pipeline
            ORDER BY occurred_at_utc DESC, audit_id DESC
            LIMIT $limit
            """;
    public const string RecoveryReviewAuditPipelineLabel = """
            SELECT audit_id, occurred_at_utc, project, pipeline, mapping, target, action, outcome,
                   label, operator_id, config_version, evidence_version, reason_code, detail, format_version
            FROM recovery_audit_log
            WHERE project=$project AND pipeline=$pipeline AND label=$label
            ORDER BY occurred_at_utc DESC, audit_id DESC
            LIMIT $limit
            """;
}
