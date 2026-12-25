using LetheWake.Contracts;
using LetheWake.Core.Translation;
using LetheWake.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using Xunit;
using K = LetheWake.Tests.W1AEvidenceTestKit;

namespace LetheWake.Tests;

/// <summary>
/// W1-02 (A): upgrade of v1.0.0 SQLite fixtures (private temp copies only), migration idempotency,
/// rollback, the SQLite-layer write fence against a pre-W1 host, WAL and the backup/restore boundary.
/// </summary>
public sealed class W1ASqliteEvidenceMigrationTests
{
    [Fact]
    public async Task Upgrade_FiveBatchFixture_IsIdempotent_AndPreservesAllLegacyRows()
    {
        var path = K.CopyFixture("five-batch.db");
        try
        {
            var beforeDump = K.LegacyRowDump(path);
            var beforeCounts = K.Counts(path);
            var identity = K.ReadActiveIdentity(path);
            Assert.Equal(5, beforeCounts["transfer_batches"]);
            Assert.Equal(1, beforeCounts["pipeline_versions"]);
            Assert.Equal(1, beforeCounts["sync_run_history"]);
            Assert.DoesNotContain("batch_evidence", K.ListTables(path));

            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);

            // Every v1.0.0 row (labels, stages, receipts, watermarks, journal) is byte-for-byte intact.
            Assert.Equal(beforeDump, K.LegacyRowDump(path));
            Assert.Equal(5, K.TableCount(path, "transfer_batches"));
            Assert.Equal(1, K.TableCount(path, "pipeline_versions"));
            Assert.Equal(1, K.TableCount(path, "sync_run_history"));
            foreach (var table in new[]
                     {
                         "batch_evidence", "batch_evidence_streams", "batch_evidence_idempotency"
                     })
            {
                Assert.Equal(0, K.TableCount(path, table));
            }

            var open = await store.GetOpenBatchesAsync(identity, default);
            Assert.Equal(5, open.Count);
            Assert.Equal(5, open.Select(batch => batch.Label).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(3, open.Count(batch => batch.Stage == BatchStage.Verified));
            Assert.Equal(2, open.Count(batch => batch.Stage == BatchStage.Dispatched));

            // InitializeAsync is idempotent: no table, index, trigger or row changes on repeats.
            var afterFirst = K.Snapshot(path);
            await store.InitializeAsync(default);
            await new SqliteStateStore(path).InitializeAsync(default);
            await store.InitializeAsync(default);
            Assert.Equal(afterFirst, K.Snapshot(path));
            Assert.Equal("ok", K.ScalarText(path, "PRAGMA integrity_check"));
            Assert.Equal(1, K.ScalarLong(path, "PRAGMA user_version"));

            // The legacy IRecoveryStore write path still works after the migration.
            var next = open.First(batch => batch.Stage == BatchStage.Dispatched);
            await store.RecordBatchAsync(identity, next with { Stage = BatchStage.Failed }, default);
            var afterLegacyWrite = await store.GetOpenBatchesAsync(identity, default);
            Assert.Equal(4, afterLegacyWrite.Count); // Failed sets open=0 exactly like the old host does
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task T07_FiveBatchUpgradedFixture_AllFiveBatchesBecomeIndependentVersionOneStreams()
    {
        var path = K.CopyFixture("five-batch.db");
        try
        {
            var identity = K.ReadActiveIdentity(path);
            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);
            var batches = await store.GetOpenBatchesAsync(identity, default);
            Assert.Equal(5, batches.Count);

            for (var i = 0; i < batches.Count; i++)
            {
                var result = await store.CommitAsync(CommitFromFixtureBatch(identity, batches[i], $"f3-key-{i}"), default);
                Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
                Assert.Equal(1, result.Version);
            }

            Assert.Equal(5, K.TableCount(path, "batch_evidence"));
            Assert.Equal(5, K.TableCount(path, "batch_evidence_streams"));
            Assert.Equal(5, K.TableCount(path, "batch_evidence_idempotency"));
            for (var i = 0; i < batches.Count; i++)
            {
                var state = await store.ReadStateAsync(K.Stream(identity, batches[i].Label), default);
                Assert.Equal(1, state!.Version);
                Assert.Equal(batches[i].Label, state.Evidence.Label);
                Assert.Equal(BatchEvidenceStage.Observed, state.Evidence.Stage);
                Assert.Equal(BatchStage.Verified, state.Batch.Stage);
                Assert.Single(await store.QueryAsync(QueryFor(identity, batches[i].Label), default));
            }

            // Re-running the migration on a live evidence database changes nothing.
            var beforeReinit = K.Snapshot(path);
            await store.InitializeAsync(default);
            Assert.Equal(beforeReinit, K.Snapshot(path));

            // A stale retry of an already applied fixture batch is a zero-pollution conflict.
            var stale = await store.CommitAsync(CommitFromFixtureBatch(identity, batches[0], "f3-key-0"), default);
            Assert.Equal(BatchEvidenceCommitOutcome.Duplicate, stale.Outcome);
            Assert.Equal(1, stale.Version);
            Assert.Equal(beforeReinit, K.Snapshot(path));

            var staleExpected = await store.CommitAsync(
                CommitFromFixtureBatch(identity, batches[1], "f3-key-new"), default);
            Assert.Equal(BatchEvidenceCommitOutcome.Conflict, staleExpected.Outcome);
            Assert.Equal(BatchEvidenceCommitCodes.VersionConflict, staleExpected.ConflictCode);
            Assert.Equal(1, staleExpected.Version);
            Assert.Equal(beforeReinit, K.Snapshot(path));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Upgrade_SuffixCollisionFixture_KeepsBothFullLabels_AndTypedQueriesNeverUseSuffix()
    {
        var path = K.CopyFixture("suffix-collision.db");
        try
        {
            var beforeDump = K.LegacyRowDump(path);
            var identity = K.ReadActiveIdentity(path);
            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);
            Assert.Equal(beforeDump, K.LegacyRowDump(path));

            var batches = await store.GetOpenBatchesAsync(identity, default);
            Assert.Equal(2, batches.Count);
            var first = batches[0];
            var second = batches[1];
            Assert.NotEqual(first.Label, second.Label);
            Assert.Equal(first.Label[^16..], second.Label[^16..]); // deliberate suffix collision

            // Committing each full label yields two independent version-1 streams.
            Assert.Equal(1, (await store.CommitAsync(CommitFromFixtureBatch(identity, first, "key-a"), default)).Version);
            Assert.Equal(1, (await store.CommitAsync(CommitFromFixtureBatch(identity, second, "key-b"), default)).Version);

            var qFirst = await store.QueryAsync(QueryFor(identity, first.Label), default);
            var qSecond = await store.QueryAsync(QueryFor(identity, second.Label), default);
            Assert.Single(qFirst);
            Assert.Single(qSecond);
            Assert.Equal(first.Label, qFirst[0].Label);
            Assert.Equal(second.Label, qSecond[0].Label);
            Assert.NotEqual(qFirst[0].Label, qSecond[0].Label);

            Assert.Equal(2, (await store.ListByLabelAsync(identity.ProjectName, identity.PipelineId,
                first.Label, default)).Count + 1);
            Assert.Single(await store.ListByLabelAsync(identity.ProjectName, identity.PipelineId,
                second.Label, default));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Upgrade_LegacyV1WatermarkFixture_PreservesLegacyWatermarksAndActiveCheckpoint()
    {
        var path = K.CopyFixture("legacy-v1-watermark.db");
        try
        {
            var beforeDump = K.LegacyRowDump(path);
            var identity = K.ReadActiveIdentity(path);
            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);

            Assert.Equal(beforeDump, K.LegacyRowDump(path));
            Assert.Equal(2, K.TableCount(path, "sync_watermarks"));
            Assert.Equal(1, K.TableCount(path, "legacy_imports"));
            Assert.NotNull(await store.GetLegacyCheckpointAsync("w0q-fixture", "legacy_orders", default));
            Assert.NotNull(await store.GetWatermarkAsync("w0q-fixture", "orders_sync", default));
            Assert.NotNull(await store.GetCheckpointAsync(identity, default));
            Assert.True((await store.GetAllWatermarksAsync("w0q-fixture", default)).Count >= 2);

            // The checkpoint JSON (including sync state) equals what the legacy reader sees.
            var checkpoint = await store.GetCheckpointAsync(identity, default);
            Assert.Equal(2000, checkpoint!.LastSequence);
            Assert.Equal("v2:6213f32c40421295c85e7fbfaa2a619c190810882ed663ce5483b47ed2a87858",
                checkpoint.SchemaFingerprint);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Upgrade_UnknownJsonFieldsFixture_PreservesUnknownColumnsAndRawJsonVerbatim()
    {
        var path = K.CopyFixture("unknown-json-fields.db");
        try
        {
            var beforeDump = K.LegacyRowDump(path);
            var checkpointBefore = K.ScalarText(path, "SELECT checkpoint FROM pipeline_versions LIMIT 1");
            var batchDataBefore = K.ScalarText(path, "SELECT data FROM transfer_batches LIMIT 1");
            var pendingBefore = K.ScalarText(path, "SELECT data FROM pending_operations LIMIT 1");
            Assert.Contains("FutureCheckpointField", checkpointBefore);
            Assert.Contains("FutureBatchField", batchDataBefore);
            Assert.Contains("FutureOpField", pendingBefore);

            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);

            Assert.Equal(beforeDump, K.LegacyRowDump(path));
            Assert.Equal(checkpointBefore, K.ScalarText(path, "SELECT checkpoint FROM pipeline_versions LIMIT 1"));
            Assert.Equal(batchDataBefore, K.ScalarText(path, "SELECT data FROM transfer_batches LIMIT 1"));
            Assert.Equal(pendingBefore, K.ScalarText(path, "SELECT data FROM pending_operations LIMIT 1"));

            // Unknown columns on old tables are untouched (the migration only adds new tables).
            Assert.Contains("future_col", K.ColumnNames(path, "pipeline_versions"));
            Assert.Contains("future_note", K.ColumnNames(path, "sync_run_history"));
            Assert.Equal("w0q-unknown-column", K.ScalarText(path, "SELECT future_col FROM pipeline_versions LIMIT 1"));
            Assert.Equal("w0q-unknown-column", K.ScalarText(path, "SELECT future_note FROM sync_run_history LIMIT 1"));

            var identity = K.ReadActiveIdentity(path);
            Assert.Single(await store.GetOpenBatchesAsync(identity, default));
            Assert.Single(await store.GetPendingAsync(identity, default));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Upgrade_OldPluginFixture_PreservesOldPluginIdentityAndBatch()
    {
        var path = K.CopyFixture("old-plugin.db");
        try
        {
            var beforeDump = K.LegacyRowDump(path);
            var identity = K.ReadActiveIdentity(path);
            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);

            Assert.Equal(beforeDump, K.LegacyRowDump(path));
            Assert.Equal("w0q-fixture-plugin", identity.ProjectName);
            Assert.Equal("plugin-orders-01", identity.PipelineId);
            Assert.NotNull(await store.GetCheckpointAsync(identity, default));
            var batch = Assert.Single(await store.GetOpenBatchesAsync(identity, default));
            Assert.Equal(BatchStage.Verified, batch.Stage);
            Assert.NotNull(batch.Receipt);
            Assert.Equal(LoadState.Visible, batch.Receipt!.State);
            Assert.Equal(1, K.TableCount(path, "transfer_batches"));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Upgrade_EmptyFixture_AllowsFirstVersionedCommitAtVersionOne()
    {
        var path = K.CopyFixture("empty.db");
        try
        {
            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);
            Assert.Equal(0, K.TableCount(path, "batch_evidence"));
            var result = await store.CommitAsync(K.Commit(K.Identity, 0, "key-1"), default);
            Assert.Equal(BatchEvidenceCommitOutcome.Applied, result.Outcome);
            Assert.Equal(1, result.Version);
            Assert.Equal(1, (await store.ReadStateAsync(K.Stream(K.Identity), default))!.Version);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Migration_InterruptedBeforeCommit_RollsBackAllSchemaAndData_ThenRetrySucceeds()
    {
        var path = K.CopyFixture("five-batch.db");
        try
        {
            var before = K.Snapshot(path);
            SqliteEvidenceFaults.Hook = point => point == SqliteEvidenceFaults.BeforeMigrationCommit
                ? new IOException("simulated_migration_interruption")
                : null;
            try
            {
                await Assert.ThrowsAsync<IOException>(() => new SqliteStateStore(path).InitializeAsync(default));
            }
            finally
            {
                SqliteEvidenceFaults.Hook = null;
            }

            // The single transaction rolled back DDL too: no evidence table, trigger or user_version remains.
            Assert.Equal(before, K.Snapshot(path));
            Assert.DoesNotContain("batch_evidence", K.ListTables(path));
            Assert.DoesNotContain("batch_evidence_schema", K.ListTables(path));
            Assert.Equal(0, K.ScalarLong(path, "PRAGMA user_version"));
            Assert.DoesNotContain("lw_w1_fence_", string.Join('|', K.ListTables(path)));

            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);
            Assert.Equal(5, K.TableCount(path, "transfer_batches"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_schema"));
            Assert.Equal(1, K.ScalarLong(path, "PRAGMA user_version"));
            Assert.Equal(5, (await store.GetOpenBatchesAsync(K.ReadActiveIdentity(path), default)).Count);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Migration_RefusesPartialEvidenceState_AndLeavesDatabaseUntouched()
    {
        var path = K.CopyFixture("empty.db");
        try
        {
            using (var raw = K.OpenRaw(path))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE batch_evidence (stray INTEGER)";
                cmd.ExecuteNonQuery();
            }

            var before = K.Snapshot(path);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SqliteStateStore(path).InitializeAsync(default));
            Assert.Contains("evidence_schema_partial_state", ex.Message);
            Assert.Equal(before, K.Snapshot(path));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Migration_RefusesUnsupportedDatabaseVersion_AndUnknownSchemaVersions()
    {
        var versionPath = K.CopyFixture("empty.db");
        try
        {
            using (var raw = K.OpenRaw(versionPath))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText = "PRAGMA user_version = 7";
                cmd.ExecuteNonQuery();
            }

            var before = K.Snapshot(versionPath);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SqliteStateStore(versionPath).InitializeAsync(default));
            Assert.Contains("evidence_schema_unsupported_database_version", ex.Message);
            Assert.Equal(before, K.Snapshot(versionPath));
        }
        finally
        {
            K.Cleanup(versionPath);
        }

        var newerPath = K.CopyFixture("empty.db");
        try
        {
            var store = new SqliteStateStore(newerPath);
            await store.InitializeAsync(default);
            using (var raw = K.OpenRaw(newerPath))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText = "UPDATE batch_evidence_schema SET version = 2";
                cmd.ExecuteNonQuery();
            }

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SqliteStateStore(newerPath).InitializeAsync(default));
            Assert.Contains("evidence_schema_unsupported_version", ex.Message);
        }
        finally
        {
            K.Cleanup(newerPath);
        }
    }

    [Fact]
    public async Task Migration_RefusesMissingFenceOrSchemaObject_TamperFailsClosed()
    {
        var dropTriggerPath = K.CopyFixture("empty.db");
        try
        {
            var store = new SqliteStateStore(dropTriggerPath);
            await store.InitializeAsync(default);
            using (var raw = K.OpenRaw(dropTriggerPath))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText = "DROP TRIGGER lw_w1_fence_sync_watermarks_insert";
                cmd.ExecuteNonQuery();
            }

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SqliteStateStore(dropTriggerPath).InitializeAsync(default));
            Assert.Contains("evidence_schema_incomplete_fence", ex.Message);
        }
        finally
        {
            K.Cleanup(dropTriggerPath);
        }

        var dropTablePath = K.CopyFixture("empty.db");
        try
        {
            var store = new SqliteStateStore(dropTablePath);
            await store.InitializeAsync(default);
            using (var raw = K.OpenRaw(dropTablePath))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText = "DROP TABLE batch_evidence_idempotency";
                cmd.ExecuteNonQuery();
            }

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SqliteStateStore(dropTablePath).InitializeAsync(default));
            Assert.Contains("evidence_schema_incomplete", ex.Message);
        }
        finally
        {
            K.Cleanup(dropTablePath);
        }
    }

    [Fact]
    public async Task Migration_RefusesUnknownTransferBatchColumns_AndNeverDropsThem()
    {
        var path = K.CopyFixture("empty.db");
        try
        {
            using (var raw = K.OpenRaw(path))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText = "ALTER TABLE transfer_batches ADD COLUMN future_extra TEXT NULL";
                cmd.ExecuteNonQuery();
                cmd.CommandText =
                    "INSERT INTO transfer_batches(project,pipeline,mapping,target,label,temporary,data,open,future_extra) " +
                    "VALUES('p','p','m','t','lbl',NULL,'{}',1,'keep-me')";
                cmd.ExecuteNonQuery();
            }

            var before = K.Snapshot(path);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SqliteStateStore(path).InitializeAsync(default));
            Assert.Contains("evidence_migration_unsupported_transfer_batches_columns", ex.Message);
            Assert.Equal(before, K.Snapshot(path));
            Assert.Contains("future_extra", K.ColumnNames(path, "transfer_batches"));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task Migration_NormalizesNullLegacyBatchLabel_AndFailsSafelyOnDuplicateKeys()
    {
        var path = K.CopyFixture("empty.db");
        try
        {
            using (var raw = K.OpenRaw(path))
            using (var cmd = raw.CreateCommand())
            {
                // SQLite historically allows NULL in a non-INTEGER PRIMARY KEY; the migration copies such
                // rows with COALESCE(label, '') instead of dropping them or crashing on the NOT NULL column.
                cmd.CommandText =
                    "INSERT INTO transfer_batches(project,pipeline,mapping,target,label,temporary,data,open) " +
                    "VALUES('p','p','m','t',NULL,NULL,'{}',1)";
                cmd.ExecuteNonQuery();
            }

            var store = new SqliteStateStore(path);
            await store.InitializeAsync(default);
            Assert.Equal(1, K.TableCount(path, "transfer_batches"));
            Assert.Equal(1, K.ScalarLong(path, "SELECT COUNT(*) FROM transfer_batches WHERE label = ''"));
            Assert.Equal(8, K.ColumnNames(path, "transfer_batches").Length);
            Assert.Equal(5, K.ScalarLong(path,
                "SELECT COUNT(*) FROM pragma_table_info('transfer_batches') WHERE pk > 0"));
        }
        finally
        {
            K.Cleanup(path);
        }

        var duplicatePath = K.CopyFixture("empty.db");
        try
        {
            using (var raw = K.OpenRaw(duplicatePath))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText =
                    "INSERT INTO transfer_batches(project,pipeline,mapping,target,label,temporary,data,open) " +
                    "VALUES('p','p','m','t',NULL,NULL,'{}',1);" +
                    "INSERT INTO transfer_batches(project,pipeline,mapping,target,label,temporary,data,open) " +
                    "VALUES('p','p','m','t',NULL,NULL,'{}',1);";
                cmd.ExecuteNonQuery();
            }

            var before = K.Snapshot(duplicatePath);
            await Assert.ThrowsAnyAsync<SqliteException>(() =>
                new SqliteStateStore(duplicatePath).InitializeAsync(default));
            Assert.Equal(before, K.Snapshot(duplicatePath));
            Assert.Equal(2, K.TableCount(duplicatePath, "transfer_batches"));

            // Fix the duplicate: after the rollback the old table is intact and one row can be relabelled.
            using (var raw = K.OpenRaw(duplicatePath))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText =
                    "UPDATE transfer_batches SET label = 'fixed' WHERE rowid = (SELECT MAX(rowid) FROM transfer_batches)";
                cmd.ExecuteNonQuery();
            }

            var store = new SqliteStateStore(duplicatePath);
            await store.InitializeAsync(default);
            Assert.Equal(2, K.TableCount(duplicatePath, "transfer_batches"));
        }
        finally
        {
            K.Cleanup(duplicatePath);
        }
    }

    [Fact]
    public async Task MigratedDatabase_OldVersionCanRead_ButEveryLegacyWriteIsFenced()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            await store.SaveWatermarkAsync("p", "t", new SyncWatermark(K.At, 5, K.At), default);
            await store.RecordBatchAsync(K.Identity, K.Batch(BatchStage.Prepared), default);
            var before = K.Snapshot(path);

            using (var raw = K.OpenRaw(path))
            {
                // Read-only access from a connection that never registered the fence function still works.
                using (var cmd = raw.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM sync_watermarks";
                    Assert.Equal(1L, Convert.ToInt64(cmd.ExecuteScalar()));
                }

                // An old host would run this DDL on InitializeAsync; CREATE TABLE IF NOT EXISTS is a no-op.
                using (var cmd = raw.CreateCommand())
                {
                    cmd.CommandText = SqliteSqlWriter.Schema + SqliteSqlWriter.RecoverySchema;
                    cmd.ExecuteNonQuery();
                }

                var legacyInserts = new (string Name, string Sql)[]
                {
                    ("sync_watermarks",
                        "INSERT INTO sync_watermarks(project_name,table_name,updated_at_utc) VALUES('old','t','2026-01-01T00:00:00+00:00')"),
                    ("sync_run_history",
                        "INSERT INTO sync_run_history(table_name,mode,started_at_utc,finished_at_utc,rows_read,rows_loaded,batches_sent,bytes_sent,succeeded,error_message) VALUES('t','Full','a','b',0,0,0,0,1,NULL)"),
                    ("run_extensions", "INSERT INTO run_extensions(run_id,rows_skipped,rows_emitted) VALUES(1,0,0)"),
                    ("inspection_history",
                        "INSERT INTO inspection_history(table_name,from_day,to_day,checked_at_utc,mismatch_count,healed_count,details_json,succeeded,error_message) VALUES('t','2026-01-01','2026-01-01','2026-01-01T00:00:00+00:00',0,0,'{}',1,NULL)"),
                    ("wide_table_run_history",
                        "INSERT INTO wide_table_run_history(wide_table_name,action,started_at_utc,finished_at_utc,succeeded) VALUES('w','a','x','y',1)"),
                    ("pipeline_versions",
                        "INSERT INTO pipeline_versions(project,pipeline,mapping,name,target,active) VALUES('old','p','m','n','t',1)"),
                    ("legacy_imports", "INSERT INTO legacy_imports(project,name,pipeline,mapping) VALUES('old','t','p','m')"),
                    ("transfer_batches",
                        "INSERT INTO transfer_batches(project,pipeline,mapping,target,label,temporary,data,open) VALUES('old','p','m','t','lbl',NULL,'{}',1)"),
                    ("pending_operations",
                        "INSERT INTO pending_operations(project,pipeline,mapping,target,id,data,open) VALUES('old','p','m','t','op','{}',1)"),
                    ("verified_repairs",
                        "INSERT INTO verified_repairs(project,pipeline,mapping,target,day_number,verified_utc_ticks) VALUES('old','p','m','t',1,1)")
                };

                foreach (var (name, sql) in legacyInserts)
                {
                    using var cmd = raw.CreateCommand();
                    cmd.CommandText = sql;
                    var ex = Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
                    Assert.True(ex.Message.Contains("lw_w1_write_authorized", StringComparison.OrdinalIgnoreCase) ||
                                ex.Message.Contains("no such function", StringComparison.OrdinalIgnoreCase),
                        $"{name}: expected the write fence to fire, got: {ex.Message}");
                }

                foreach (var sql in new[]
                         {
                             "UPDATE sync_watermarks SET last_sequence = 99",
                             "DELETE FROM sync_watermarks",
                             "UPDATE transfer_batches SET open = 0",
                             "DELETE FROM pending_operations"
                         })
                {
                    using var cmd = raw.CreateCommand();
                    cmd.CommandText = sql;
                    var ex = Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
                    Assert.Contains("lw_w1_write_authorized", ex.Message, StringComparison.OrdinalIgnoreCase);
                }
            }

            Assert.Equal(before, K.Snapshot(path)); // nothing the old connection attempted changed a row

            // The W1 store (authorized connection) still writes normally after the fence.
            Assert.Equal(BatchEvidenceCommitOutcome.Applied,
                (await store.CommitAsync(K.Commit(K.Identity, 0, "key-1"), default)).Outcome);
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task EvidenceTables_AreAppendOnly_EvenOnAnAuthorizedConnection()
    {
        var path = K.NewDatabasePath();
        try
        {
            var store = await K.InitializedAsync(path);
            await store.CommitAsync(K.Commit(K.Identity, 0, "key-1"), default);
            var before = K.Snapshot(path);

            using var raw = K.OpenRaw(path);
            raw.CreateFunction(SqliteSqlWriter.WriteFenceFunction, static () => 1L);

            foreach (var sql in new[]
                     {
                         "UPDATE batch_evidence SET evidence_json = 'tampered'",
                         "DELETE FROM batch_evidence",
                         "UPDATE batch_evidence_idempotency SET content_hash = 'tampered'",
                         "DELETE FROM batch_evidence_idempotency",
                         "DELETE FROM batch_evidence_streams"
                     })
            {
                using var cmd = raw.CreateCommand();
                cmd.CommandText = sql;
                Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
            }

            Assert.Equal(before, K.Snapshot(path));
            Assert.Equal(1, K.TableCount(path, "batch_evidence"));
            Assert.Equal(1, K.TableCount(path, "batch_evidence_streams"));
        }
        finally
        {
            K.Cleanup(path);
        }
    }

    [Fact]
    public async Task WalJournal_CommitSurvivesReopen_AndBackupRestoreBoundaryIsExplicit()
    {
        var path = K.NewDatabasePath();
        var backup = K.NewDatabasePath();
        try
        {
            using (var raw = K.OpenRaw(path))
            using (var cmd = raw.CreateCommand())
            {
                cmd.CommandText = "PRAGMA journal_mode=WAL";
                Assert.Equal("wal", Convert.ToString(cmd.ExecuteScalar())!.ToLowerInvariant());
            }

            var store = await K.InitializedAsync(path);
            var identity = K.Identity;
            Assert.Equal(1, (await store.CommitAsync(K.Commit(identity, 0, "key-1"), default)).Version);

            // Reopen a new connection and verify WAL is still the journal mode and the commit is durable.
            var reopened = new SqliteStateStore(path);
            await reopened.InitializeAsync(default);
            Assert.Equal(1, (await reopened.ReadStateAsync(K.Stream(identity), default))!.Version);
            Assert.Equal("wal", K.ScalarText(path, "PRAGMA journal_mode").ToLowerInvariant());

            // A consistent SQLite online backup (covers the WAL content) restores the version-1 state.
            using (var source = K.OpenRaw(path))
            using (var destination = new SqliteConnection(new SqliteConnectionStringBuilder
                   {
                       DataSource = backup, Pooling = false
                   }.ToString()))
            {
                destination.Open();
                source.BackupDatabase(destination);
            }

            var backupStore = new SqliteStateStore(backup);
            await backupStore.InitializeAsync(default);
            Assert.Equal(1, (await backupStore.ReadStateAsync(K.Stream(identity), default))!.Version);

            // Advance the original to version 2, then restore the version-1 backup over it.
            Assert.Equal(2, (await reopened.CommitAsync(K.Commit(identity, 1, "key-2", attempt: 2), default)).Version);
            Assert.Equal(2, (await reopened.ReadStateAsync(K.Stream(identity), default))!.Version);

            TestDatabase.Release(path);
            foreach (var sidecar in new[] { path + "-wal", path + "-shm" })
            {
                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                }
            }

            File.Copy(backup, path, overwrite: true);
            var afterRestore = new SqliteStateStore(path);
            await afterRestore.InitializeAsync(default);
            Assert.Equal(1, (await afterRestore.ReadStateAsync(K.Stream(identity), default))!.Version);

            // Boundary: a local restore silently rolls the versioned state back. It is only safe while no
            // remote effect from the later version exists; otherwise reconciliation must come first.
            K.WriteProof("w1a-wal-restore-boundary.json", new
            {
                journalMode = "wal",
                versionBeforeRestore = 2,
                versionAfterRestore = 1,
                boundary = "restoring a local backup discards later local versions; remote effects from them are not undone"
            });
        }
        finally
        {
            K.Cleanup(path);
            K.Cleanup(backup);
        }
    }

    private static BatchEvidenceCommit CommitFromFixtureBatch(
        PipelineIdentity identity, TransferBatch batch, string idempotencyKey)
    {
        var target = new BatchEvidenceTarget
        {
            TargetKey = identity.TargetKey,
            TargetInstance = "w0q-fixture-instance",
            TargetDatabase = "w0q-fixture-db",
            TargetTable = "ods_orders"
        };
        var range = new BatchRange
        {
            Split = batch.Split,
            Ordinal = batch.Ordinal,
            ExpectedRows = batch.ExpectedRows,
            SourceRowEnd = batch.SourceRowEnd,
            Through = batch.Through,
            Boundary = batch.Boundary,
            TemporaryPartition = batch.TemporaryPartition
        };
        var evidence = new BatchEvidence
        {
            ProjectName = identity.ProjectName,
            PipelineId = identity.PipelineId,
            MappingHash = identity.MappingHash,
            TargetKey = identity.TargetKey,
            TargetInstance = target.TargetInstance,
            TargetDatabase = target.TargetDatabase,
            TargetTable = target.TargetTable,
            Label = batch.Label,
            Digest = batch.Digest,
            Range = range,
            Attempt = 1,
            Stage = BatchEvidenceStage.Observed,
            Source = BatchEvidenceSource.LoadStateQuery,
            ObservedAtUtc = K.At,
            RemoteState = "VISIBLE",
            TransactionId = "fixture-txn"
        };
        return new BatchEvidenceCommit
        {
            Identity = identity,
            Batch = batch with { Stage = BatchStage.Verified },
            Evidence = evidence,
            ExpectedTarget = target,
            ExpectedVersion = 0,
            IdempotencyKey = idempotencyKey
        };
    }

    private static BatchEvidenceQuery QueryFor(PipelineIdentity identity, string label) => new()
    {
        ProjectName = identity.ProjectName,
        PipelineId = identity.PipelineId,
        MappingHash = identity.MappingHash,
        TargetKey = identity.TargetKey,
        Label = label
    };
}