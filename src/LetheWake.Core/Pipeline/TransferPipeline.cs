using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using LetheWake.Core.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using LetheWake.Contracts;
using LetheWake.Contracts.Plugins.V1;
using LetheWake.Core.Plugins;
using LetheWake.Core.Transforms;
using LetheWake.Core.Planning;
using LetheWake.Core.Translation;
using LetheWake.Core.Mapping;
using LetheWake.Core.Reconciliation;

namespace LetheWake.Core.Pipeline;

internal sealed class TransferStatistics
{
    public VerificationOutcome? Verification;
    public long RowsRead;
    public long RowsLoaded;
    public long RowsSkipped;
    public long RowsEmitted;
    public readonly ConcurrentDictionary<string, string> Decisions = new();
    public long BytesSent;
    public int BatchesSent;
    public bool HasPriorWrites;
    public SyncWatermark? Observed;
    public Exception? FirstError;
    public readonly ConcurrentQueue<Exception> SecondaryErrors = new();

    public SyncRunReport Report(string table, SyncMode mode, DateTimeOffset started, Exception? error = null) =>
        new(table, mode, started, DateTimeOffset.UtcNow, RowsRead, RowsLoaded, BatchesSent, BytesSent,
            error is null, error?.Message)
        {
            Verification = Verification,
            RowsSkippedByTransform = RowsSkipped, RowsEmitted = RowsEmitted,
            DecisionDigest = Decisions.IsEmpty ? null : TablePlan.Hash(Decisions.OrderBy(p => p.Key, StringComparer.Ordinal))
        };
}

internal sealed partial class TransferPipeline(
    IBatchTarget sink,
    IRecoveryStore journal,
    PipelineIdentity identity,
    TableSyncConfig input,
    TableSyncConfig table,
    IProgressSink? progress, TransformChain? transforms = null, string? binding = null, string? through = null,
    bool reconcileExisting = false, TransferRunOptions? options = null, ChangedKeyVerifier? verifier = null)
{
    private sealed record RawBatch(string Split, int Ordinal, long Rows, IEncodedBatch Buffer,
        long SourceRowEnd, string? Decisions, List<ExpectedRow>? Expectations);
    private readonly string _layout = TablePlan.LayoutHashFor(input, table, reconcileExisting);
    private readonly ConcurrentDictionary<(string, int), TransferBatch> _verified = new();
    private readonly string _runId = Guid.NewGuid().ToString("N");
    private bool _collectStages;

    private static bool Valid(TransferBatch batch, StreamLoadResult receipt, TableSyncConfig target) =>
        BatchDelivery.Accepts(receipt, batch.Label, batch.ExpectedRows, target.TargetTable);

    private async Task ConfirmAsync(TransferBatch batch, BatchResponse response, int? attempt = null)
    {
        var confirmStarted = _collectStages ? Stopwatch.GetTimestamp() : 0;
        var receipt = response.Receipt;
        if (batch.Receipt is { } prior) receipt = LoadEvidence.Combine(prior, receipt);
        if (batch.Evidence?.TransactionId is { } oldId && response.Evidence?.TransactionId is { } newId && oldId != newId)
            receipt = receipt with { Confirmation = LoadState.Pending, Message = LoadEvidence.Conflict };
        var accepted = Valid(batch, receipt, table);
        var failed = receipt.State == LoadState.Failed && receipt.Label == batch.Label &&
            (receipt.TargetTable is null || receipt.TargetTable == table.TargetTable);
        var stage = accepted ? BatchStage.Verified : failed ? BatchStage.Failed : BatchStage.Dispatched;
        if (_collectStages)
        {
            RunDiagnosticsScope.RecordStage(new RunStageSample
            {
                Stage = RunStageKind.Confirm,
                DurationMs = Stopwatch.GetElapsedTime(confirmStarted).TotalMilliseconds,
                Rows = batch.ExpectedRows,
                Label = batch.Label,
                Attempt = attempt
            });
        }

        // The remote call may have succeeded even if the caller cancelled in the meantime.
        var persistStarted = _collectStages ? Stopwatch.GetTimestamp() : 0;
        try
        {
            await journal.RecordBatchAsync(identity, batch with { Receipt = receipt, Evidence = response.Evidence ?? batch.Evidence, Stage = stage }, CancellationToken.None);
        }
        finally
        {
            if (_collectStages)
            {
                RunDiagnosticsScope.RecordStage(new RunStageSample
                {
                    Stage = RunStageKind.Persist,
                    DurationMs = Stopwatch.GetElapsedTime(persistStarted).TotalMilliseconds,
                    Rows = batch.ExpectedRows,
                    Label = batch.Label,
                    Attempt = attempt
                });
            }
        }

        if (!accepted)
        {
            var code = failed ? "load_failed" : receipt.State == LoadState.Visible ? "load_count_unverified" : "load_pending";
            throw new InvalidOperationException(
                $"{code}: {batch.Label}, state={receipt.State}, expected={batch.ExpectedRows}, loaded={receipt.LoadedRows}, filtered={receipt.FilteredRows}, {receipt.Message}");
        }
    }

    private async Task ReconcileAsync(SyncMode mode, SyncWatermark? boundary, string? temporary,
        TransferStatistics stats, CancellationToken ct)
    {
        foreach (var batch in await journal.GetOpenBatchesAsync(identity, ct))
        {
            if (batch.TemporaryPartition != temporary) continue;
            if (batch.FormatVersion != 1 || !Enum.IsDefined(batch.Stage) || batch.Evidence is { FormatVersion: not 1 })
                throw new InvalidOperationException("recovery_format_unsupported");
            if (batch.Binding != binding || batch.LayoutHash is { } layout && layout != _layout ||
                batch.Through != through && batch.Stage != BatchStage.Prepared)
                throw new InvalidOperationException("recovery_binding_mismatch");
            if (batch.Stage == BatchStage.Prepared)
            {
                // No request is issued until the Dispatched transition is durable.
                await journal.RecordBatchAsync(identity, batch with { Stage = BatchStage.Failed }, ct);
                continue;
            }
            if (batch.Mode != mode) throw new InvalidOperationException($"recovery_mode_required: {batch.Mode}");

            if (batch.Stage == BatchStage.Dispatched)
            {
                var queried = await QueryStateAsync(batch.Label, ct);
                try
                {
                    await ConfirmAsync(batch, queried);
                }
                catch (Exception error)
                {
                    if (_collectStages)
                    {
                        RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
                        {
                            EventId = DiagnosticEventIds.NewEventId(),
                            OccurredAtUtc = DateTimeOffset.UtcNow,
                            Stage = DiagnosticStage.Response,
                            ErrorCategory = FailureCategory(error),
                            ErrorCode = SafeCode(error) ?? "load_state_confirmation_failed",
                            Label = batch.Label,
                            ExceptionType = error.GetType().Name,
                            FormatVersion = 1
                        });
                    }

                    throw;
                }
            }

            else if (batch.Stage != BatchStage.Verified || batch.Receipt is null || !Valid(batch, batch.Receipt, table))
                throw new InvalidOperationException("recovery_receipt_invalid");

            stats.HasPriorWrites = true;
            if (boundary?.LastUpdateTime == batch.Boundary?.LastUpdateTime &&
                boundary?.LastSequence == batch.Boundary?.LastSequence && boundary?.Position == batch.Boundary?.Position)
            {
                if (!_verified.TryAdd((batch.Split, batch.Ordinal), batch))
                    throw new InvalidOperationException("duplicate_recovery_position");
            }
            else
            {
                throw new InvalidOperationException("recovery_boundary_changed");
            }
        }
    }

    private async Task<BatchResponse> QueryStateAsync(string label, CancellationToken ct)
    {
        var started = _collectStages ? Stopwatch.GetTimestamp() : 0;
        BatchResponse response;
        try
        {
            response = await sink.QueryAsync(label, ct);
        }
        catch (Exception error)
        {
            if (_collectStages)
            {
                RunDiagnosticsScope.RecordStage(new RunStageSample
                {
                    Stage = RunStageKind.QueryState,
                    DurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    Label = label
                });
                RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
                {
                    EventId = DiagnosticEventIds.NewEventId(),
                    OccurredAtUtc = DateTimeOffset.UtcNow,
                    Stage = DiagnosticStage.QueryState,
                    ErrorCategory = FailureCategory(error),
                    ErrorCode = SafeCode(error) ?? "load_state_query_failed",
                    Label = label,
                    ExceptionType = error.GetType().Name,
                    Summary = "load_state_query_failed",
                    FormatVersion = 1
                });
            }

            throw;
        }

        if (_collectStages)
        {
            RunDiagnosticsScope.RecordStage(new RunStageSample
            {
                Stage = RunStageKind.QueryState,
                DurationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                Label = label
            });
            var receipt = response.Receipt;
            RunDiagnosticsScope.RecordEvent(new DiagnosticEvent
            {
                EventId = DiagnosticEventIds.NewEventId(),
                OccurredAtUtc = DateTimeOffset.UtcNow,
                Stage = DiagnosticStage.QueryState,
                ErrorCategory = DiagnosticErrorCategory.None,
                ErrorCode = null,
                Label = label,
                RemoteState = receipt.State.ToString(),
                Summary = "state=" + receipt.State,
                FormatVersion = 1
            });
        }

        return response;
    }

    public async Task RunAsync(SyncMode mode, IReadOnlyList<SplitSpec> splits,
        Func<SplitSpec, CancellationToken, IAsyncEnumerable<RowRecord>> read,
        SyncWatermark? boundary, string? temporary, TransferStatistics stats, CancellationToken ct)
    {
        var runOptions = options ?? TransferRunOptions.Current ?? TransferRunOptions.Default;
        _collectStages = RunDiagnosticsScope.Collector is not null;
        var collectStages = _collectStages;
        var trace = runOptions.Trace;
        var drainBudget = runOptions.DrainBudget;
        if (drainBudget != Timeout.InfiniteTimeSpan && drainBudget < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), "drain_budget_invalid");
        var executionBinding = runOptions.ExecutionBinding;
        if (executionBinding is not null) VerifyExecutionBinding(executionBinding);
        var coordinator = runOptions.RecoveryCoordinator;
        if (coordinator is not null && executionBinding is null)
            throw new InvalidOperationException("execution_snapshot_required");

        // W3: the saved explicit mapping and the proven lossless default policy travel the same
        // road for projection, DDL and here. Resolve once before any source read or remote write;
        // an unconfirmed/blocked/invalid mapping or schema-aligned mismatch throws before a row is
        // read and therefore before any watermark or receipt can move.
        IReadOnlyList<MappingDecision>? mappingDecisions = null;
        if (table.ResolvedSchema is not null && RequiresMappingPolicy(table.ResolvedSchema, table))
        {
            mappingDecisions = MappingExecutionPolicy.RequireDecisionsForTable(
                table.ResolvedSchema, table, null, ct);
        }

        RecoveryCoordinationRequest? coordinationBase = null;
        if (coordinator is not null)
        {
            coordinationBase = new RecoveryCoordinationRequest
            {
                Identity = executionBinding!.Identity,
                ExpectedTarget = executionBinding.ExpectedTarget,
                Mode = mode,
                RunId = _runId,
                Binding = binding,
                LayoutHash = _layout,
                Through = through,
                TemporaryPartition = temporary,
                Boundary = boundary
            };
            var begin = await coordinator.BeginRunAsync(coordinationBase, ct);
            ValidateCoordinationResult(begin);
            if (begin.Action != RecoveryNextAction.None) throw CoordinationStopped(begin);
            await ApplyVerifiedLabelsAsync(begin.VerifiedLabels, mode, boundary, stats, ct);
        }
        else
        {
            await ReconcileAsync(mode, boundary, temporary, stats, ct);
        }

        if (splits.Count == 0) throw new InvalidOperationException("empty_split_plan");
        var writers = !sink.Concurrent || mode != SyncMode.Full && table.IncrementalStrategy == IncrementalStrategy.OracleMlog
            ? 1 : table.WriteParallelism;
        var channel = Channel.CreateBounded<RawBatch>(new BoundedChannelOptions(Math.Max(2, writers))
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = writers == 1,
            SingleWriter = splits.Count == 1
        });
        var validate = TargetKey.CreateValidator(input);
        var validateOutput = transforms is null ? null : TargetKey.CreateValidator(table);

        // dispatch is the stop-taking-new-work signal (first failure or caller cancellation).
        // drain is a *separate* signal for requests that are already durably Dispatched; it is only
        // tripped when the bounded drain budget expires, never by a mere dispatch stop.
        using var dispatch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var drain = new CancellationTokenSource();
        var watermarkLock = new Lock();
        var errorGate = new object();
        ExceptionDispatchInfo? cause = null;
        var seenErrors = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var inFlight = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        ConcurrentDictionary<Exception, (string Label, int? Attempt, DiagnosticStage Stage)>? failureContexts =
            collectStages
                ? new ConcurrentDictionary<Exception, (string Label, int? Attempt, DiagnosticStage Stage)>(
                    ReferenceEqualityComparer.Instance)
                : null;
        var stopping = 0;
        var userCancelWon = 0;

        void RecordStage(double durationMs, RunStageKind stage, long? rows = null, long? rawBytes = null,
            long? compressedBytes = null, string? label = null, int? attempt = null)
        {
            if (!collectStages) return;
            RunDiagnosticsScope.RecordStage(new RunStageSample
            {
                Stage = stage,
                DurationMs = durationMs,
                Rows = rows,
                RawBytes = rawBytes,
                CompressedBytes = compressedBytes,
                Label = label,
                Attempt = attempt
            });
        }

        void Emit(DiagnosticEvent diagnosticEvent)
        {
            if (runOptions.DiagnosticEvents is { } sinkEvents)
            {
                try
                {
                    sinkEvents.Record(diagnosticEvent);
                }
                catch
                {
                    // Diagnostics are a best-effort side channel; they must never alter the transfer outcome.
                }
            }

            if (collectStages)
            {
                // The ambient diagnostics scope owns RunId / ProjectName / PipelineId. The legacy
                // transfer options sink above keeps the original event unchanged.
                RunDiagnosticsScope.RecordEvent(diagnosticEvent with
                {
                    RunId = null,
                    ProjectName = null,
                    PipelineId = null
                });
            }
        }

        void EmitFailure(Exception error)
        {
            (string Label, int? Attempt, DiagnosticStage Stage) failureContext = default;
            if (failureContexts is not null)
            {
                failureContexts.TryGetValue(error, out failureContext);
            }
            var category = FailureCategory(error);
            if (error is OperationCanceledException)
            {
                category = ct.IsCancellationRequested || drain.IsCancellationRequested
                    ? DiagnosticErrorCategory.Cancellation
                    : DiagnosticErrorCategory.Timeout;
            }

            var errorCode = SafeCode(error);
            if (string.IsNullOrWhiteSpace(errorCode))
            {
                errorCode = error is System.Net.Http.HttpRequestException
                    ? "doris_put_failed"
                    : "transfer_failed";
            }

            Emit(new DiagnosticEvent
            {
                EventId = DiagnosticEventIds.NewEventId(),
                OccurredAtUtc = DateTimeOffset.UtcNow,
                Stage = failureContext.Stage == default ? DiagnosticStage.Request : failureContext.Stage,
                ErrorCategory = category,
                ProjectName = identity.ProjectName,
                PipelineId = identity.PipelineId,
                RunId = _runId,
                Label = failureContext.Label,
                Attempt = failureContext.Attempt,
                ErrorCode = errorCode,
                HttpStatus = error is System.Net.Http.HttpRequestException { StatusCode: { } status }
                    ? (int)status
                    : null,
                ExceptionType = error.GetType().Name,
                FormatVersion = 1
            });
        }

        void StopDispatching(Exception error)
        {
            stats.FirstError = error;
            trace?.RecordFirstError(error);
            EmitFailure(error);
            try
            {
                dispatch.Cancel();
            }
            catch (AggregateException)
            {
                // Cancellation callbacks must not replace the first failure.
            }
        }

        void NoteFailure(Exception error)
        {
            if (error is AggregateException aggregate)
            {
                foreach (var inner in aggregate.Flatten().InnerExceptions) NoteFailure(inner);
                return;
            }

            var cancelled = error is OperationCanceledException &&
                (ct.IsCancellationRequested || dispatch.IsCancellationRequested || drain.IsCancellationRequested);
            var first = false;
            var secondary = false;
            lock (errorGate)
            {
                if (!seenErrors.Add(error)) return;
                if (cancelled || Volatile.Read(ref userCancelWon) == 1 || cause is not null)
                {
                    stats.SecondaryErrors.Enqueue(error);
                    secondary = true;
                }
                else
                {
                    cause = ExceptionDispatchInfo.Capture(error);
                    first = true;
                }
            }

            if (first)
            {
                StopDispatching(error);
            }
            else if (secondary)
            {
                trace?.RecordSecondaryError(error);
            }
        }

        void ArmDrainBudget()
        {
            if (Interlocked.Exchange(ref stopping, 1) != 0) return;
            bool cancelFirst;
            lock (errorGate) cancelFirst = ct.IsCancellationRequested && cause is null;
            if (cancelFirst) Volatile.Write(ref userCancelWon, 1);
            trace?.ReportStopping(cancelFirst ? "user_cancelled" : "failure", inFlight.Count);
            if (drainBudget == Timeout.InfiniteTimeSpan) return;
            // Hand the in-flight requests a bounded grace period; after it the drain token is tripped
            // (a tracked cancellation request). Whatever happens, every holder is still awaited below.
            drain.CancelAfter(drainBudget <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1) : drainBudget);
        }

        using var dispatchRegistration = dispatch.Token.Register(ArmDrainBudget);
        using var drainRegistration = drain.Token.Register(() =>
        {
            var timedOut = inFlight.Keys.ToArray();
            trace?.ReportDrainBudgetExceeded(timedOut);
            Emit(new DiagnosticEvent
            {
                EventId = DiagnosticEventIds.NewEventId(),
                OccurredAtUtc = DateTimeOffset.UtcNow,
                Stage = DiagnosticStage.Request,
                ErrorCategory = DiagnosticErrorCategory.Timeout,
                ProjectName = identity.ProjectName,
                PipelineId = identity.PipelineId,
                RunId = _runId,
                ErrorCode = "drain_budget_exceeded",
                CancelReason = "drain_budget_exceeded",
                FormatVersion = 1
            });
        });

        async ValueTask Produce(SplitSpec split, CancellationToken token)
        {
            // Never contend on a shared counter for every row. Publish deltas before dispatch,
            // at progress intervals, and on every exit (including cancellation and source errors).
            int readDelta = 0, emittedDelta = 0, skippedDelta = 0;
            void PublishCounters(bool report)
            {
                if (readDelta == 0 && emittedDelta == 0 && skippedDelta == 0) return;
                var rows = Interlocked.Add(ref stats.RowsRead, readDelta);
                Interlocked.Add(ref stats.RowsEmitted, emittedDelta);
                if (skippedDelta > 0) Interlocked.Add(ref stats.RowsSkipped, skippedDelta);
                readDelta = emittedDelta = skippedDelta = 0;
                if (report) progress?.Report(table.Name, "read", rows);
            }
            try
            {
                using var encoder = mappingDecisions is not null && sink is IMappingAwareBatchTarget mappedTarget
                    ? mappedTarget.Encoder(mappingDecisions)
                    : sink.Encoder();
                using var decisions = transforms is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var decisionBuffer = decisions is null ? null : new ArrayBufferWriter<byte>();
                using var decisionWriter = decisionBuffer is null ? null : new Utf8JsonWriter(decisionBuffer);
                var splitKey = JsonSerializer.Serialize(split, split.GetType());
                using var expectedEncoder = verifier == null ? null : new DorisRowEncoder();
                List<ExpectedRow>? expected = verifier == null ? null : [];
                int count = 0, ordinal = 0;
                long readTicks = 0, encodeTicks = 0;
                long inputOffset = 0;
                DateTimeOffset? time = null;
                long? sequence = null;
                async Task Flush()
                {
                    PublishCounters(false);
                    if (count == 0) return;
                    var raw = new RawBatch(splitKey, ordinal++, count, encoder.Detach(), inputOffset,
                        decisions is null ? null : Convert.ToHexStringLower(decisions.GetCurrentHash()), expected);
                    if (expected != null) expected = [];
                    if (collectStages)
                    {
                        RecordStage(readTicks * 1000.0 / Stopwatch.Frequency, RunStageKind.Read, rows: count);
                        RecordStage(encodeTicks * 1000.0 / Stopwatch.Frequency, RunStageKind.Encode, rows: count,
                            rawBytes: raw.Buffer.Memory.Length);
                    }

                    readTicks = 0;
                    encodeTicks = 0;
                    count = 0;
                    var enqueueStarted = PipelineMetrics.BeginEnqueue();
                    try
                    {
                        PipelineMetrics.Encoded(raw.Buffer.Memory.Length);
                        await channel.Writer.WriteAsync(raw, token);
                    }
                    catch
                    {
                        raw.Buffer.Dispose();
                        throw;
                    }
                    // Ownership has transferred. Never dispose a queued buffer on an observer error.
                    PipelineMetrics.EndEnqueue(enqueueStarted,
                        enqueueStarted != 0 && channel.Reader.CanCount ? channel.Reader.Count : null);
                }

                await using var rows = read(split, token).GetAsyncEnumerator(token);
                while (true)
                {
                    var readStarted = collectStages ? Stopwatch.GetTimestamp() : 0;
                    bool hasNext;
                    try
                    {
                        hasNext = await rows.MoveNextAsync();
                    }
                    finally
                    {
                        if (collectStages)
                        {
                            readTicks += Stopwatch.GetTimestamp() - readStarted;
                        }
                    }

                    if (!hasNext) break;
                    var row = rows.Current;
                    token.ThrowIfCancellationRequested();
                    if (++readDelta == 4096) PublishCounters(true);
                    inputOffset++;
                    validate(row);
                    if (row.Values.Length != input.Columns.Count) throw new InvalidOperationException("projection_mismatch");
                    if (row.WatermarkTime.HasValue && (!time.HasValue || row.WatermarkTime > time)) time = row.WatermarkTime;
                    if (row.WatermarkSequence.HasValue && (!sequence.HasValue || row.WatermarkSequence > sequence)) sequence = row.WatermarkSequence;
                    var projected = transforms is null ? row : transforms.Apply(row,
                        snapshot: mode != SyncMode.Incremental && !reconcileExisting);
                    if (decisions is not null)
                    {
                        decisionBuffer!.ResetWrittenCount();
                        decisionWriter!.Reset(decisionBuffer);
                        JsonSerializer.Serialize(decisionWriter, row.Values);
                        decisionWriter.Flush();
                        decisions.AppendData(decisionBuffer.WrittenSpan);
                        decisions.AppendData(projected is null ? "skip"u8 : projected.Operation == RowOperation.Delete ? "delete"u8 : "emit"u8);
                    }
                    if (projected is null)
                    {
                        skippedDelta++;
                        continue;
                    }
                    var encodeStarted = collectStages ? Stopwatch.GetTimestamp() : 0;
                    try
                    {
                        validateOutput?.Invoke(projected);
                        var before = encoder.WrittenBytes;
                        encoder.AppendRow(projected);
                        expected?.Add(verifier!.Capture(projected, expectedEncoder!));
                        if (encoder.WrittenBytes - before > table.MaxBatchBytes) throw new InvalidOperationException("row_too_large");
                    }
                    finally
                    {
                        if (collectStages)
                        {
                            encodeTicks += Stopwatch.GetTimestamp() - encodeStarted;
                        }
                    }

                    emittedDelta++;
                    if (++count >= table.BatchRowCount || encoder.WrittenBytes >= table.MaxBatchBytes) await Flush();
                }
                await Flush();
                if (decisions is not null) stats.Decisions[splitKey] = Convert.ToHexStringLower(decisions.GetHashAndReset());
                lock (watermarkLock)
                {
                    var current = stats.Observed;
                    if (current?.LastUpdateTime is { } t && (time is null || t > time)) time = t;
                    if (current?.LastSequence is { } s && (sequence is null || s > sequence)) sequence = s;
                    if (time.HasValue || sequence.HasValue)
                    {
                        stats.Observed = new SyncWatermark(time, sequence, DateTimeOffset.UtcNow);
                    }
                }
            }
            catch (Exception ex)
            {
                NoteFailure(ex);
                throw;
            }
            finally
            {
                PublishCounters(false);
            }
        }

        async Task ProduceAll()
        {
            try
            {
                await Parallel.ForEachAsync(splits, new ParallelOptions
                {
                    MaxDegreeOfParallelism = table.Parallelism,
                    CancellationToken = dispatch.Token
                }, Produce);
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                NoteFailure(ex);
                channel.Writer.TryComplete();
            }
        }

        async Task WriteAll()
        {
            try
            {
                while (true)
                {
                    if (!channel.Reader.TryRead(out var raw))
                    {
                        try
                        {
                            if (!await channel.Reader.WaitToReadAsync(dispatch.Token)) break;
                        }
                        catch (OperationCanceledException) when (dispatch.IsCancellationRequested)
                        {
                            break;
                        }
                        continue;
                    }
                    if (dispatch.IsCancellationRequested)
                    {
                        // A dequeued-but-not-started batch was never handed to the transport.
                        raw.Buffer.Dispose();
                        break;
                    }
                    await ProcessAsync(raw);
                }
            }
            catch (Exception ex)
            {
                NoteFailure(ex);
            }
        }

        async Task ProcessAsync(RawBatch raw)
        {
            using var buffer = raw.Buffer;
            var digest = Convert.ToHexStringLower(SHA256.HashData(buffer.Memory.Span));
            if (_verified.TryRemove((raw.Split, raw.Ordinal), out var replay))
            {
                if (replay.Digest != digest || replay.ExpectedRows != raw.Rows ||
                    replay.SourceRowEnd is { } end && raw.SourceRowEnd != end ||
                    replay.DecisionDigest != raw.Decisions)
                    throw new InvalidOperationException($"recovery_content_changed: {replay.Label}");
                Interlocked.Add(ref stats.RowsLoaded, raw.Rows);
                return;
            }

            var compressStarted = collectStages ? Stopwatch.GetTimestamp() : 0;
            using var compressed = sink.Prepare(buffer);
            var payload = (compressed ?? buffer).Memory;
            var label = $"lw_{_runId}_{TablePlan.Hash(raw.Split)[..16]}_{raw.Ordinal}_{digest[..16]}";
            if (collectStages && compressed is not null)
            {
                RecordStage(Stopwatch.GetElapsedTime(compressStarted).TotalMilliseconds, RunStageKind.Compress,
                    rows: raw.Rows,
                    rawBytes: buffer.Memory.Length,
                    compressedBytes: payload.Length,
                    label: label,
                    attempt: 1);
            }

            var batch = new TransferBatch(label, _runId, mode, raw.Split, raw.Ordinal, digest, raw.Rows,
                temporary, boundary, BatchStage.Prepared)
            {
                Binding = binding, Through = through, LayoutHash = _layout,
                DecisionDigest = raw.Decisions, SourceRowEnd = raw.SourceRowEnd
            };
            await journal.RecordBatchAsync(identity, batch, dispatch.Token);
            if (verifier != null) await verifier.SaveAsync(batch, raw.Expectations!, dispatch.Token);
            progress?.Report(table.Name, "prepared", Interlocked.Read(ref stats.RowsRead));
            batch = batch with { Stage = BatchStage.Dispatched };
            await journal.RecordBatchAsync(identity, batch, dispatch.Token);
            var evidenceSink = sink as IEvidenceAwareBatchSink;
            BatchResponse result = default!;
            var attempt = 1;
            while (true)
            {
                Interlocked.Increment(ref stats.BatchesSent);
                Interlocked.Add(ref stats.BytesSent, payload.Length);
                var started = Stopwatch.GetTimestamp();
                inFlight[batch.Label] = batch.Label;
                BatchTransportOutcome? outcome;
                IDisposable? payloadReference = buffer is PooledByteBuffer pooled ? pooled.AcquireReference() : null;
                try
                {
                    // Dispatch cancellation stops taking new batches. The request that is already durably
                    // Dispatched keeps ownership of its payload; only expiry of the drain budget trips its token.
                    if (evidenceSink is not null)
                    {
                        trace?.RegisterEvidenceAwareSend();
                        outcome = await evidenceSink.SendWithEvidenceAsync(batch, payload, drain.Token);
                        result = new BatchResponse(outcome.Receipt);
                    }
                    else
                    {
                        outcome = null;
                        result = await sink.SendAsync(batch, payload, drain.Token);
                    }
                }
                catch (Exception error)
                {
                    if (failureContexts is not null)
                    {
                        failureContexts[error] = (batch.Label, attempt, DiagnosticStage.Request);
                    }

                    throw;
                }
                finally
                {
                    payloadReference?.Dispose();
                    inFlight.TryRemove(batch.Label, out _);
                    PipelineMetrics.Batch(sink.ProviderId, started);
                    if (collectStages)
                    {
                        RecordStage(Stopwatch.GetElapsedTime(started).TotalMilliseconds, RunStageKind.Upload,
                            rows: raw.Rows,
                            rawBytes: buffer.Memory.Length,
                            compressedBytes: payload.Length,
                            label: batch.Label,
                            attempt: attempt);
                    }
                }

                if (coordinator is not null)
                {
                    var observed = outcome ?? LegacyOutcome(batch, result.Receipt);
                    var observationId = Guid.NewGuid().ToString("N");
                    var decision = await coordinator.DecideAsync(coordinationBase! with
                    {
                        Batch = batch, Outcome = observed, ObservationId = observationId, Attempt = attempt
                    }, CancellationToken.None);
                    ValidateCoordinationResult(decision);
                    if (decision.Action == RecoveryNextAction.SendOriginal)
                    {
                        // Only the 05-C2 coordinator can authorise a resend; it is limited to this exact
                        // batch (same label, digest, range and binding) and the next attempt number.
                        ValidateSendOriginalDecision(decision, executionBinding!, batch);
                        if (attempt >= MaxCoordinatedAttempts)
                            throw new InvalidOperationException("recovery_resend_limit_exceeded");
                        attempt++;
                        continue;
                    }
                    if (decision.Action is not (RecoveryNextAction.None or RecoveryNextAction.CommitProgress))
                        throw CoordinationStopped(decision);
                }
                else if (executionBinding is not null && journal is IBatchEvidenceCommitter committer)
                {
                    await CommitObservationAsync(committer, executionBinding, batch,
                        outcome ?? LegacyOutcome(batch, result.Receipt), attempt,
                        Guid.NewGuid().ToString("N"), CancellationToken.None);
                }
                break;
            }
            progress?.Report(table.Name, "remote", Interlocked.Read(ref stats.RowsRead));
            try
            {
                await ConfirmAsync(batch, result, attempt);
            }
            catch (Exception error)
            {
                if (failureContexts is not null)
                {
                    failureContexts[error] = (batch.Label, attempt, DiagnosticStage.Response);
                }

                throw;
            }

            var loaded = Interlocked.Add(ref stats.RowsLoaded, raw.Rows);
            progress?.Report(table.Name, "visible", loaded);
        }

        var consumers = Enumerable.Range(0, writers).Select(_ => WriteAll()).ToArray();
        try
        {
            await Task.WhenAll([ProduceAll(), .. consumers]);
        }
        finally
        {
            while (channel.Reader.TryRead(out var pending)) pending.Buffer.Dispose();
        }

        if (Volatile.Read(ref userCancelWon) == 1) ct.ThrowIfCancellationRequested();
        cause?.Throw();
        ct.ThrowIfCancellationRequested();
        if (stats.RowsRead != stats.RowsEmitted + stats.RowsSkipped || stats.RowsLoaded != stats.RowsEmitted)
            throw new InvalidOperationException("load_count_unverified");
        if (!_verified.IsEmpty) throw new InvalidOperationException("recovery_batches_missing");
    }

    /// <summary>
    /// True when a table has to pass the strict mapping gate before encoding: any explicit
    /// override, or any numeric source column whose default policy must be proven (including
    /// unconstrained NUMBER which the resolver keeps NeedsConfirmation).
    /// </summary>
    private static bool RequiresMappingPolicy(TableSchema schema, TableSyncConfig table)
    {
        if (table.MappingOverrides is { Count: > 0 })
        {
            return true;
        }

        foreach (var column in SchemaFingerprint.Project(schema, table))
        {
            if (column.CanonicalType is CanonicalType.Int32 or CanonicalType.Int64 or
                CanonicalType.Decimal or CanonicalType.Double)
            {
                return true;
            }
        }

        return false;
    }

    private static DiagnosticErrorCategory FailureCategory(Exception error) => error switch
    {
        OperationCanceledException => DiagnosticErrorCategory.Timeout,
        TimeoutException => DiagnosticErrorCategory.Timeout,
        System.Net.Http.HttpRequestException { StatusCode: not null } => DiagnosticErrorCategory.HttpStatus,
        System.Net.Http.HttpRequestException => DiagnosticErrorCategory.Network,
        System.Net.Sockets.SocketException => DiagnosticErrorCategory.Network,
        System.IO.IOException => DiagnosticErrorCategory.Network,
        InvalidDataException => DiagnosticErrorCategory.Validation,
        FormatException => DiagnosticErrorCategory.Format,
        ArgumentException => DiagnosticErrorCategory.Validation,
        _ => DiagnosticErrorCategory.Unknown
    };

    private static string? SafeCode(Exception error)
    {
        var message = error.Message;
        var colon = message.IndexOf(':');
        var head = (colon >= 0 ? message[..colon] : message).Trim();
        return head.Length is > 0 and <= 64 && head.All(c => char.IsAsciiLetterLower(c) || c == '_') ? head : null;
    }
}
