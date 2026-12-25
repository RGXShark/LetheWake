using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LetheWake.Contracts;
using LetheWake.Core.Pipeline;
using LetheWake.Core.Plugins;
using LetheWake.Core.Security;
using LetheWake.Core.Translation;

namespace LetheWake.Sink.Doris;

public sealed partial class DorisStreamLoadSink
{
    private const int MaxResponseBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Detailed variant of <see cref="WriteStreamLoadAsync"/>: one PUT attempt (with authorized
    /// FE鈫払E redirects), then state verification and optional history count verification. This
    /// method never decides to resend or to switch compression.
    /// </summary>
    public async Task<BatchTransportOutcome> WriteStreamLoadDetailedAsync(
        DorisSinkConfig sink,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _ = DorisCompressionGate.ResolveExplicit(compression);
        var collector = new DorisDiagnosticCollector(_diagnosticSink, label, compression, payload.Length);
        var endpoints = ParseEndpoints(sink.DirectToBe && !string.IsNullOrWhiteSpace(sink.BeHttpEndpoints)
            ? sink.BeHttpEndpoints
            : sink.FeHttpEndpoints);
        if (endpoints.Length == 0)
        {
            collector.Add(DiagnosticStage.Request, DiagnosticErrorCategory.Validation, "missing_load_endpoint");
            return BuildOutcome(UnknownReceipt(label, "missing_load_endpoint", "stream_load"), collector,
                BatchEvidenceSource.PutResponse, compression, null, ambiguousOverride: true);
        }

        var (username, password) = CredentialResolver.ResolveDorisCredentials(sink);
        var index = (uint)Interlocked.Increment(ref _endpointCursor) % endpoints.Length;
        var baseUrl = endpoints[index].TrimEnd('/');
        var requestUrl = $"{baseUrl}/api/{Uri.EscapeDataString(sink.Database)}/{Uri.EscapeDataString(table.TargetTable)}/_stream_load";
        var initialUri = new Uri(requestUrl);
        var beHttpEndpoints = ParseEndpoints(sink.BeHttpEndpoints ?? string.Empty);
        var hasBeHttpEndpoints = beHttpEndpoints.Length > 0;
        var trustedEndpoints = DorisRedirectPolicy.TrustedHosts(
            ParseEndpoints(sink.FeHttpEndpoints).Concat(beHttpEndpoints));

        BatchTransportOutcome put;
        using var send = CreateDeadline(sink, ct);
        try
        {
            put = await SendStreamLoadPutAsync(initialUri, trustedEndpoints, hasBeHttpEndpoints, username, password,
                table, payload, label, compression, temporaryPartitionName, collector, ct, send.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            collector.Add(DiagnosticStage.Request, DiagnosticErrorCategory.Timeout, "load_response_timeout");
            put = BuildOutcome(UnknownReceipt(label, "load_response_timeout", "stream_load"), collector,
                BatchEvidenceSource.PutResponse, compression, null, ambiguousOverride: true);
        }

        if (!StringComparer.Ordinal.Equals(label, put.Receipt.Label) || put.Receipt.State == LoadState.Failed)
        {
            return put;
        }

        if (put.Receipt.State == LoadState.Visible && HasCounts(put.Receipt))
        {
            return put;
        }

        var query = await QueryLoadCoreAsync(sink, label, ct, collector);
        var combined = LoadEvidence.Combine(put.Receipt, query.Receipt);
        string? txnConflict = null;
        if (put.TransactionId is { } oldId && query.TransactionId is { } newId &&
            !string.Equals(oldId, newId, StringComparison.Ordinal))
        {
            collector.Add(DiagnosticStage.Validate, DiagnosticErrorCategory.Validation, "load_txn_id_conflict");
            combined = combined with { Confirmation = LoadState.Pending, Message = "load_txn_id_conflict" };
            txnConflict = "load_txn_id_conflict";
        }

        if (combined.Message == LoadEvidence.Conflict)
        {
            collector.Add(DiagnosticStage.Validate, DiagnosticErrorCategory.Validation, LoadEvidence.Conflict);
        }

        return BuildOutcome(combined, collector, BatchEvidenceSource.PutResponse, compression, put.HttpStatus,
            transactionId: put.TransactionId ?? query.TransactionId,
            remoteState: put.RemoteStateRaw ?? query.RemoteStateRaw,
            requestRejected: put.RequestRejected,
            redirectRejected: put.RedirectRejected,
            errorCodeOverride: combined.Message == LoadEvidence.Conflict
                ? LoadEvidence.Conflict
                : txnConflict,
            ambiguousOverride: put.RequestRejected || combined.State is LoadState.Pending or LoadState.Committed);
    }

    /// <summary>Detailed variant of <see cref="QueryLoadAsync"/>. Never sends a PUT or data.</summary>
    public async Task<BatchTransportOutcome> QueryLoadDetailedAsync(
        DorisSinkConfig sink, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var collector = new DorisDiagnosticCollector(_diagnosticSink, label, null, null);
        return await QueryLoadCoreAsync(sink, label, ct, collector);
    }

    private async Task<BatchTransportOutcome> QueryLoadCoreAsync(
        DorisSinkConfig sink, string label, CancellationToken ct, DorisDiagnosticCollector collector)
    {
        var endpoints = ParseEndpoints(sink.FeHttpEndpoints);
        if (endpoints.Length == 0)
        {
            collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.Validation, "missing_load_state_endpoint");
            return BuildOutcome(UnknownReceipt(label, "missing_load_state_endpoint"), collector,
                BatchEvidenceSource.LoadStateQuery, null, null, ambiguousOverride: true);
        }

        var (username, password) = CredentialResolver.ResolveDorisCredentials(sink);
        var attempts = Math.Clamp(sink.MaxRetries, 0, 60) + 1;
        var result = UnknownReceipt(label, null);
        int? lastStatus = null;
        string? transactionId = null;
        var requestRejected = false;
        var redirectRejected = false;
        string? remoteStateRaw = null;
        using var deadline = CreateDeadline(sink, ct);
        try
        {
            for (var i = 0; i < attempts; i++)
            {
                if (i > 0)
                {
                    await Task.Delay(Math.Min(1000, 100 * i), deadline.Token);
                }

                var one = await QueryLoadStateOnceAsync(endpoints[i % endpoints.Length], sink.Database, label,
                    username, password, deadline.Token, collector);
                lastStatus = one.HttpStatus ?? lastStatus;
                transactionId ??= one.TransactionId;
                requestRejected |= one.RequestRejected;
                redirectRejected |= one.RedirectRejected;
                remoteStateRaw = one.RemoteStateRaw ?? remoteStateRaw;

                var merged = LoadEvidence.Combine(result, one.Receipt);
                if (merged.Message == LoadEvidence.Conflict && result.Message != LoadEvidence.Conflict)
                {
                    collector.Add(DiagnosticStage.Validate, DiagnosticErrorCategory.Validation, LoadEvidence.Conflict);
                }

                result = merged;
                if (result.Message == LoadEvidence.Conflict)
                {
                    break;
                }

                if (result.State == LoadState.Failed)
                {
                    break;
                }

                if (result.State == LoadState.Visible)
                {
                    if (sink.ReadStreamLoadHistory && !HasCounts(result))
                    {
                        var history = await WithLoadHistoryAsync(sink, result, deadline.Token, collector);
                        result = history.Result;
                        transactionId ??= history.TransactionId;
                    }

                    break;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = result with { Message = "load_verification_timeout" };
            collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.Timeout, "load_verification_timeout");
        }

        if (result.State == LoadState.Visible && !HasCounts(result) && !sink.ReadStreamLoadHistory)
        {
            result = result with { Message = "load_history_disabled" };
        }

        var source = result.ConfirmedBy == "show_stream_load"
            ? BatchEvidenceSource.StreamLoadHistoryQuery
            : BatchEvidenceSource.LoadStateQuery;
        return BuildOutcome(result, collector, source, null, lastStatus, transactionId,
            remoteState: remoteStateRaw, requestRejected: requestRejected, redirectRejected: redirectRejected);
    }

    private async Task<BatchTransportOutcome> QueryLoadStateOnceAsync(
        string feBaseUrl,
        string database,
        string label,
        string username,
        string password,
        CancellationToken timeoutToken,
        DorisDiagnosticCollector collector)
    {
        var url = $"{feBaseUrl.TrimEnd('/')}/api/{Uri.EscapeDataString(database)}/get_load_state?label={Uri.EscapeDataString(label)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var authBytes = Encoding.UTF8.GetBytes($"{username}:{password}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));

        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutToken);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400)
            {
                collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.Validation,
                    "load_state_query_redirect_rejected", status);
                return QueryFailureOutcome(label, collector, status, "load_state_query_redirect_rejected",
                    redirectRejected: true);
            }

            string? body;
            try
            {
                var read = await ReadBoundedAsync(response.Content, timeoutToken);
                if (read.TooLarge)
                {
                    collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.ResponseParse,
                        "load_state_query_too_large", status);
                    return QueryFailureOutcome(label, collector, status, "load_state_query_too_large");
                }

                body = read.Text;
            }
            catch (OperationCanceledException) when (!timeoutToken.IsCancellationRequested)
            {
                collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.Timeout,
                    "load_state_query_timeout", status);
                return QueryFailureOutcome(label, collector, status, "load_state_query_timeout");
            }
            catch (Exception ex) when (!timeoutToken.IsCancellationRequested && IsAmbiguousTransportError(ex))
            {
                collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.Network,
                    "load_state_query_unavailable", status, exceptionType: ex.GetType().Name);
                return QueryFailureOutcome(label, collector, status, "load_state_query_unavailable");
            }

            if (status is 401 or 403)
            {
                collector.Add(DiagnosticStage.QueryState,
                    status == 401 ? DiagnosticErrorCategory.Authentication : DiagnosticErrorCategory.Permission,
                    "load_state_query_unauthorized", status);
                return QueryFailureOutcome(label, collector, status, "load_state_query_unauthorized",
                    requestRejected: true);
            }

            if (status == 404)
            {
                collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.HttpStatus,
                    "load_state_query_not_found", status);
                return QueryFailureOutcome(label, collector, status, "load_state_query_not_found",
                    requestRejected: true);
            }

            if (status is < 200 or >= 300)
            {
                var code = $"load_state_query_http_{status}";
                collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.HttpStatus, code, status);
                return QueryFailureOutcome(label, collector, status, code, requestRejected: status is >= 400 and < 500);
            }

            DorisParsedLoadState parsed;
            try
            {
                parsed = DorisResponseParser.ParseLoadState(label, body ?? string.Empty);
            }
            catch (JsonException ex)
            {
                collector.Add(DiagnosticStage.Parse, DiagnosticErrorCategory.ResponseParse,
                    "load_state_parse_error", status, exceptionType: ex.GetType().Name);
                return QueryFailureOutcome(label, collector, status, "load_state_parse_error");
            }

            if (!parsed.ValidEnvelope)
            {
                var code = parsed.ErrorCode ?? "load_state_unavailable";
                collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.ResponseParse, code, status,
                    parsed.RemoteStateRaw, parsed.TransactionId, loadBytes: parsed.LoadBytes);
                return BuildOutcome(parsed.Receipt, collector, BatchEvidenceSource.LoadStateQuery, null, status,
                    parsed.TransactionId, parsed.TransactionIdInvalid, parsed.RemoteStateRaw,
                    loadBytes: parsed.LoadBytes, ambiguousOverride: true);
            }

            var receipt = parsed.Receipt;
            if (receipt.State == LoadState.Failed)
            {
                collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.RemoteRejected,
                    "load_state_aborted", status, parsed.RemoteStateRaw, parsed.TransactionId,
                    loadBytes: parsed.LoadBytes);
            }
            else
            {
                collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.None, null, status,
                    parsed.RemoteStateRaw, parsed.TransactionId, loadBytes: parsed.LoadBytes, rows: RowsOf(receipt));
            }

            if (parsed.TransactionIdInvalid)
            {
                collector.Add(DiagnosticStage.Parse, DiagnosticErrorCategory.ResponseParse,
                    "load_txn_id_invalid", status, parsed.RemoteStateRaw);
            }

            return BuildOutcome(receipt, collector, BatchEvidenceSource.LoadStateQuery, null, status,
                parsed.TransactionId, parsed.TransactionIdInvalid, parsed.RemoteStateRaw,
                loadBytes: parsed.LoadBytes);
        }
        catch (OperationCanceledException) when (!timeoutToken.IsCancellationRequested)
        {
            collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.Timeout,
                "load_state_query_timeout", exceptionType: "OperationCanceledException");
            return QueryFailureOutcome(label, collector, null, "load_state_query_timeout");
        }
        catch (Exception ex) when (!timeoutToken.IsCancellationRequested && IsAmbiguousTransportError(ex))
        {
            collector.Add(DiagnosticStage.QueryState, DiagnosticErrorCategory.Network,
                "load_state_query_unavailable", exceptionType: ex.GetType().Name);
            return QueryFailureOutcome(label, collector, null, "load_state_query_unavailable");
        }
    }

    private static BatchTransportOutcome QueryFailureOutcome(
        string label,
        DorisDiagnosticCollector collector,
        int? httpStatus,
        string code,
        bool requestRejected = false,
        bool redirectRejected = false)
    {
        var receipt = new StreamLoadResult(label, "UNKNOWN", null, null, 0, code, LoadState.Pending,
            ConfirmedBy: "get_load_state");
        return BuildOutcome(receipt, collector, BatchEvidenceSource.LoadStateQuery, null, httpStatus,
            requestRejected: requestRejected, redirectRejected: redirectRejected, ambiguousOverride: true);
    }

    private sealed record DorisHistoryOutcome(
        StreamLoadResult Result, string? TransactionId, bool TransactionIdInvalid, bool ErrorUrlReturned, long? LoadBytes);

    private async Task<DorisHistoryOutcome> WithLoadHistoryAsync(
        DorisSinkConfig sink, StreamLoadResult result, CancellationToken ct, DorisDiagnosticCollector collector)
    {
        var statement = DorisLoadSqlWriter.WriteLoadHistory(sink.Database, result.Label);
        DorisSqlQueryResult query;
        try
        {
            query = await _sqlQuery.QueryAsync(sink, statement, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.Unknown,
                "load_history_unavailable", exceptionType: ex.GetType().Name);
            return new(result with { Message = "load_history_unavailable" }, null, false, false, null);
        }

        if (!query.IsSuccess)
        {
            var code = query.Failure switch
            {
                DorisSqlFailureKind.PermissionDenied or DorisSqlFailureKind.AuthenticationFailed =>
                    "load_history_permission_denied",
                DorisSqlFailureKind.Timeout => "load_history_timeout",
                DorisSqlFailureKind.ConnectionUnavailable => "load_history_connection_unavailable",
                _ => "load_history_unavailable"
            };
            var category = query.Failure switch
            {
                DorisSqlFailureKind.PermissionDenied or DorisSqlFailureKind.AuthenticationFailed =>
                    DiagnosticErrorCategory.Permission,
                DorisSqlFailureKind.Timeout => DiagnosticErrorCategory.Timeout,
                DorisSqlFailureKind.ConnectionUnavailable => DiagnosticErrorCategory.Network,
                _ => DiagnosticErrorCategory.Unknown
            };
            collector.Add(DiagnosticStage.QueryHistory, category, code);
            return new(result with { Message = code }, null, false, false, null);
        }

        StreamLoadResult? verified = null;
        string? transactionId = null;
        var transactionInvalid = false;
        var errorUrlReturned = false;
        long? loadBytes = null;
        foreach (var row in query.Rows)
        {
            var name = DorisSqlRow.Get(row, "Label");
            var db = DorisSqlRow.Get(row, "Db");
            var table = DorisSqlRow.Get(row, "Table");
            var status = DorisSqlRow.Get(row, "Status");
            if (!string.Equals(name, result.Label, StringComparison.Ordinal) ||
                !string.Equals(db, sink.Database, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(table) ||
                !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (verified is not null)
            {
                collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.Validation, "ambiguous_load_history");
                return new(result with { Message = "ambiguous_load_history" }, null, false, false, null);
            }

            long? Count(string column) => DorisSqlRow.GetCount(row, column);
            var rowBytes = Count("LoadBytes");
            errorUrlReturned |= !string.IsNullOrWhiteSpace(DorisSqlRow.Get(row, "ErrorUrl", "ErrorURL"));
            var (rowTxn, rowTxnInvalid) = NormalizeTransactionId(
                DorisSqlRow.Get(row, "TxnId", "TxnID", "TransactionId", "TransactionID"));
            transactionId ??= rowTxn;
            transactionInvalid |= rowTxnInvalid;
            loadBytes ??= rowBytes;
            verified = LoadEvidence.Combine(result, result with
            {
                LoadedRows = Count("LoadedRows"),
                FilteredRows = Count("FilteredRows"),
                TotalRows = Count("TotalRows"),
                UnselectedRows = Count("UnselectedRows"),
                LoadBytes = rowBytes ?? result.LoadBytes,
                TargetTable = table,
                ConfirmedBy = "show_stream_load"
            });
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.None, null,
                remoteState: "SUCCESS", transactionId: rowTxn, loadBytes: rowBytes, rows: RowsOf(verified));
        }

        if (verified is null)
        {
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.Validation, "load_history_missing");
            return new(result with { Message = "load_history_missing" }, null, false, false, null);
        }

        if (!HasCounts(verified))
        {
            verified = verified with { Message = "load_history_counts_missing" };
        }

        return new(verified, transactionId, transactionInvalid, errorUrlReturned, loadBytes);
    }

    private async Task<BatchTransportOutcome> SendStreamLoadPutAsync(
        Uri initialUri,
        IReadOnlySet<string> trustedEndpoints,
        bool beEndpointsConfigured,
        string username,
        string password,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName,
        DorisDiagnosticCollector collector,
        CancellationToken callerToken,
        CancellationToken timeoutToken)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { DorisRedirectPolicy.Normalize(initialUri) };
        var current = initialUri;
        var redirects = 0;
        int? firstHttpStatus = null;

        while (true)
        {
            HttpResponseMessage response;
            using (var request = BuildStreamLoadRequest(current.AbsoluteUri, username, password, table, payload, label,
                       compression, temporaryPartitionName))
            {
                try
                {
                    response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutToken);
                }
                catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
                {
                    collector.Add(DiagnosticStage.Request, DiagnosticErrorCategory.Timeout,
                        "load_response_timeout", exceptionType: ex.GetType().Name);
                    return BuildOutcome(UnknownReceipt(label, "load_response_timeout", "stream_load"), collector,
                        BatchEvidenceSource.PutResponse, compression, firstHttpStatus, ambiguousOverride: true);
                }
                catch (Exception ex) when (!callerToken.IsCancellationRequested && IsAmbiguousTransportError(ex))
                {
                    collector.Add(DiagnosticStage.Request, DiagnosticErrorCategory.Network,
                        "load_response_unavailable", exceptionType: ex.GetType().Name);
                    return BuildOutcome(
                        UnknownReceipt(label, $"load_response_unavailable: {ex.GetType().Name}", "stream_load"),
                        collector, BatchEvidenceSource.PutResponse, compression, firstHttpStatus,
                        ambiguousOverride: true);
                }
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                firstHttpStatus ??= status;
                if (status is 307 or 308)
                {
                    var location = response.Headers.Location;
                    Uri? target = null;
                    if (location is not null)
                    {
                        try
                        {
                            target = location.IsAbsoluteUri ? location : new Uri(current, location);
                        }
                        catch (UriFormatException)
                        {
                            target = null;
                        }
                    }

                    var decision = DorisRedirectPolicy.Evaluate(current, target, trustedEndpoints, visited, redirects,
                        beEndpointsConfigured: beEndpointsConfigured);
                    if (!decision.Allowed)
                    {
                        var code = decision.ErrorCode ?? "redirect_invalid_location";
                        collector.Add(DiagnosticStage.Redirect, DiagnosticErrorCategory.Validation, code, status);
                        return BuildOutcome(
                            UnknownReceipt(label, code, "stream_load"), collector,
                            BatchEvidenceSource.PutResponse, compression, status,
                            redirectRejected: true, redirectCount: redirects, ambiguousOverride: true);
                    }

                    collector.Add(DiagnosticStage.Redirect, DiagnosticErrorCategory.None, null, status);
                    redirects++;
                    visited.Add(DorisRedirectPolicy.Normalize(decision.Target!));
                    current = decision.Target!;
                    continue;
                }

                if (status is >= 300 and < 400)
                {
                    const string code = "redirect_status_unsupported";
                    collector.Add(DiagnosticStage.Redirect, DiagnosticErrorCategory.Validation, code, status);
                    return BuildOutcome(UnknownReceipt(label, code, "stream_load"), collector,
                        BatchEvidenceSource.PutResponse, compression, status,
                        redirectRejected: true, redirectCount: redirects, ambiguousOverride: true);
                }

                string? body;
                try
                {
                    var read = await ReadBoundedAsync(response.Content, timeoutToken);
                    if (read.TooLarge)
                    {
                        collector.Add(DiagnosticStage.Response, DiagnosticErrorCategory.ResponseParse,
                            "load_response_too_large", status);
                        return BuildOutcome(UnknownReceipt(label, "load_response_too_large", "stream_load"), collector,
                            BatchEvidenceSource.PutResponse, compression, status, ambiguousOverride: true);
                    }

                    body = read.Text;
                }
                catch (OperationCanceledException ex) when (!callerToken.IsCancellationRequested)
                {
                    collector.Add(DiagnosticStage.Response, DiagnosticErrorCategory.Timeout,
                        "load_response_timeout", status, exceptionType: ex.GetType().Name);
                    return BuildOutcome(UnknownReceipt(label, "load_response_timeout", "stream_load"), collector,
                        BatchEvidenceSource.PutResponse, compression, status, ambiguousOverride: true);
                }
                catch (Exception ex) when (!callerToken.IsCancellationRequested && IsAmbiguousTransportError(ex))
                {
                    collector.Add(DiagnosticStage.Response, DiagnosticErrorCategory.Network,
                        "load_response_unavailable", status, exceptionType: ex.GetType().Name);
                    return BuildOutcome(
                        UnknownReceipt(label, $"load_response_unavailable: {ex.GetType().Name}", "stream_load"),
                        collector, BatchEvidenceSource.PutResponse, compression, status, ambiguousOverride: true);
                }

                if (status is >= 200 and < 300)
                {
                    return ParseSuccessfulPutHttp(label, body, status, compression, redirects, collector);
                }

                if (status is >= 400 and < 500)
                {
                    return ClassifyRejectedPut(label, body, status, compression, redirects, collector);
                }

                return ClassifyAmbiguousPut(label, body, status, compression, redirects, collector);
            }
        }
    }

    private static BatchTransportOutcome ParseSuccessfulPutHttp(
        string label,
        string? body,
        int status,
        CompressionKind compression,
        int redirects,
        DorisDiagnosticCollector collector)
    {
        DorisParsedLoadResponse parsed;
        try
        {
            parsed = DorisResponseParser.ParseStreamLoad(label, body ?? string.Empty);
        }
        catch (JsonException ex)
        {
            collector.Add(DiagnosticStage.Parse, DiagnosticErrorCategory.ResponseParse, "load_response_invalid",
                status, exceptionType: ex.GetType().Name);
            return BuildOutcome(UnknownReceipt(label, "load_response_invalid", "stream_load"), collector,
                BatchEvidenceSource.PutResponse, compression, status, redirectCount: redirects,
                ambiguousOverride: true);
        }

        var receipt = parsed.Receipt;
        var isLabelMismatch = !string.Equals(receipt.Label, label, StringComparison.Ordinal);
        string? primary = null;
        var category = DiagnosticErrorCategory.None;
        if (isLabelMismatch)
        {
            primary = "load_label_mismatch";
            category = DiagnosticErrorCategory.Validation;
        }
        else if (receipt.State == LoadState.Failed || parsed.ErrorCodes.Count > 0)
        {
            primary = parsed.ErrorCode ?? "load_status_failed";
            category = DiagnosticErrorCategory.RemoteRejected;
        }

        collector.Add(DiagnosticStage.Response, category, primary, status, parsed.RemoteStateRaw,
            parsed.TransactionId, loadBytes: parsed.LoadBytes, rows: RowsOf(receipt));
        if (parsed.TransactionIdInvalid)
        {
            collector.Add(DiagnosticStage.Parse, DiagnosticErrorCategory.ResponseParse, "load_txn_id_invalid", status,
                parsed.RemoteStateRaw, loadBytes: parsed.LoadBytes, rows: RowsOf(receipt));
        }
        if (parsed.ErrorUrlReturned)
        {
            // Presence only: the value is never stored, logged or followed.
            collector.Add(DiagnosticStage.Response, DiagnosticErrorCategory.None, "load_error_url_present",
                status, parsed.RemoteStateRaw, parsed.TransactionId);
        }

        return BuildOutcome(receipt, collector, BatchEvidenceSource.PutResponse, compression, status,
            parsed.TransactionId, parsed.TransactionIdInvalid, parsed.RemoteStateRaw,
            requestRejected: receipt.State == LoadState.Failed, redirectCount: redirects,
            errorUrlReturned: parsed.ErrorUrlReturned, loadBytes: parsed.LoadBytes,
            remoteErrorCodes: parsed.ErrorCodes);
    }

    private static BatchTransportOutcome ClassifyRejectedPut(
        string label,
        string? body,
        int status,
        CompressionKind compression,
        int redirects,
        DorisDiagnosticCollector collector)
    {
        var parsed = TryParsePutBody(label, body);
        var raw = parsed?.RemoteStateRaw;
        var primary = parsed?.ErrorCode ?? $"doris_put_http_{status}";
        var category = status == 401
            ? DiagnosticErrorCategory.Authentication
            : status == 403 ? DiagnosticErrorCategory.Permission : DiagnosticErrorCategory.HttpStatus;
        collector.Add(DiagnosticStage.Response, category, primary, status, raw, parsed?.TransactionId);
        if (parsed?.TransactionIdInvalid == true)
        {
            collector.Add(DiagnosticStage.Parse, DiagnosticErrorCategory.ResponseParse, "load_txn_id_invalid", status, raw);
        }
        if (parsed?.ErrorUrlReturned == true)
        {
            collector.Add(DiagnosticStage.Response, DiagnosticErrorCategory.None, "load_error_url_present", status, raw,
                parsed.TransactionId);
        }

        // HTTP 4xx rejects THIS request only. It proves nothing about earlier attempts with the same
        // complete label: the lead ruling keeps the observation ambiguous and lets 05-C2 decide retry.
        var receipt = new StreamLoadResult(label, raw ?? "UNKNOWN", null, null, 0, primary, LoadState.Pending,
            ExistingJobStatus: parsed?.Receipt.ExistingJobStatus, ConfirmedBy: "stream_load");
        return BuildOutcome(receipt, collector, BatchEvidenceSource.PutResponse, compression, status,
            parsed?.TransactionId, parsed?.TransactionIdInvalid ?? false, raw,
            requestRejected: true, redirectCount: redirects,
            errorUrlReturned: parsed?.ErrorUrlReturned ?? false, remoteErrorCodes: parsed?.ErrorCodes,
            ambiguousOverride: true);
    }

    private static BatchTransportOutcome ClassifyAmbiguousPut(
        string label,
        string? body,
        int status,
        CompressionKind compression,
        int redirects,
        DorisDiagnosticCollector collector)
    {
        var parsed = TryParsePutBody(label, body);
        var raw = parsed?.RemoteStateRaw;
        var primary = $"doris_put_http_{status}";
        collector.Add(DiagnosticStage.Response, DiagnosticErrorCategory.HttpStatus, primary, status, raw,
            parsed?.TransactionId);
        if (parsed?.ErrorUrlReturned == true)
        {
            collector.Add(DiagnosticStage.Response, DiagnosticErrorCategory.None, "load_error_url_present", status, raw,
                parsed.TransactionId);
        }
        var receipt = new StreamLoadResult(label, raw ?? "UNKNOWN", null, null, 0, primary, LoadState.Pending,
            ConfirmedBy: "stream_load");
        return BuildOutcome(receipt, collector, BatchEvidenceSource.PutResponse, compression, status,
            parsed?.TransactionId, parsed?.TransactionIdInvalid ?? false, raw,
            redirectCount: redirects, errorUrlReturned: parsed?.ErrorUrlReturned ?? false,
            remoteErrorCodes: parsed?.ErrorCodes, ambiguousOverride: true);
    }

    private static DorisParsedLoadResponse? TryParsePutBody(string label, string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            return DorisResponseParser.ParseStreamLoad(label, body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<BatchTransportOutcome> QueryTransactionDetailedAsync(
        DorisSinkConfig sink, string label, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var collector = new DorisDiagnosticCollector(_diagnosticSink, label, null, null);
        var statement = DorisLoadSqlWriter.WriteShowTransaction(sink.Database, label);
        DorisSqlQueryResult query;
        try
        {
            query = await _sqlQuery.QueryAsync(sink, statement, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.Timeout,
                "transaction_lookup_unavailable");
            return TransactionPending(label, collector, "transaction_lookup_unavailable", requestRejected: false);
        }

        if (!query.IsSuccess)
        {
            var category = query.Failure switch
            {
                DorisSqlFailureKind.PermissionDenied or DorisSqlFailureKind.AuthenticationFailed =>
                    DiagnosticErrorCategory.Permission,
                DorisSqlFailureKind.Timeout => DiagnosticErrorCategory.Timeout,
                DorisSqlFailureKind.ConnectionUnavailable => DiagnosticErrorCategory.Network,
                _ => DiagnosticErrorCategory.Unknown
            };
            collector.Add(DiagnosticStage.QueryHistory, category, "transaction_lookup_unavailable");
            return TransactionPending(label, collector, "transaction_lookup_unavailable",
                requestRejected: query.Failure is DorisSqlFailureKind.PermissionDenied
                    or DorisSqlFailureKind.AuthenticationFailed);
        }

        var matches = new List<IReadOnlyDictionary<string, string?>>();
        foreach (var row in query.Rows)
        {
            if (string.Equals(DorisSqlRow.Get(row, "Label"), label, StringComparison.Ordinal))
            {
                matches.Add(row);
            }
        }

        if (matches.Count == 0)
        {
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.Validation, "transaction_not_found");
            return TransactionPending(label, collector, "transaction_not_found", requestRejected: false);
        }

        var states = new Dictionary<string, (string? Status, string? Txn, bool TxnInvalid)>(StringComparer.Ordinal);
        foreach (var row in matches)
        {
            var statusText = DorisSqlRow.Get(row, "Status");
            var (txnText, txnInvalid) = NormalizeTransactionId(
                DorisSqlRow.Get(row, "TransactionId", "TransactionID", "TxnId", "TxnID"));
            var key = $"{statusText ?? string.Empty}\u001f{txnText ?? string.Empty}";
            states.TryAdd(key, (statusText, txnText, txnInvalid));
        }

        if (states.Count > 1)
        {
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.Validation,
                "transaction_lookup_ambiguous");
            var receipt = new StreamLoadResult(label, "UNKNOWN", null, null, 0, "transaction_lookup_ambiguous",
                LoadState.Pending, ConfirmedBy: "show_transaction");
            return BuildOutcome(receipt, collector, BatchEvidenceSource.TransactionQuery, null, null,
                ambiguousOverride: true);
        }

        var single = states.Values.First();
        var rawStatus = single.Status;
        if (string.IsNullOrWhiteSpace(rawStatus))
        {
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.ResponseParse,
                "transaction_lookup_malformed");
            return TransactionPending(label, collector, "transaction_lookup_malformed", requestRejected: false);
        }

        var state = DorisResponseParser.MapRemoteState(rawStatus);
        var mapped = new StreamLoadResult(label, rawStatus, null, null, 0, null, state,
            ConfirmedBy: "show_transaction");
        if (state == LoadState.Failed)
        {
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.RemoteRejected,
                "transaction_aborted", remoteState: rawStatus, transactionId: single.Txn);
        }
        else
        {
            collector.Add(DiagnosticStage.QueryHistory, DiagnosticErrorCategory.None, null,
                remoteState: rawStatus, transactionId: single.Txn);
        }

        if (single.TxnInvalid)
        {
            collector.Add(DiagnosticStage.Parse, DiagnosticErrorCategory.ResponseParse,
                "load_txn_id_invalid", remoteState: rawStatus);
        }

        return BuildOutcome(mapped, collector, BatchEvidenceSource.TransactionQuery, null, null,
            single.Txn, single.TxnInvalid, rawStatus);
    }

    public async Task<StreamLoadResult> QueryTransactionAsync(DorisSinkConfig sink, string label, CancellationToken ct) =>
        (await QueryTransactionDetailedAsync(sink, label, ct)).Receipt;

    private static BatchTransportOutcome TransactionPending(
        string label, DorisDiagnosticCollector collector, string code, bool requestRejected)
    {
        var receipt = new StreamLoadResult(label, "UNKNOWN", null, null, 0, code, LoadState.Pending,
            ConfirmedBy: "show_transaction");
        return BuildOutcome(receipt, collector, BatchEvidenceSource.TransactionQuery, null, null,
            requestRejected: requestRejected, ambiguousOverride: true);
    }

    /// <summary>Read-only target readiness probe; issues only DESCRIBE (never DDL or a load PUT).</summary>
    public async Task<DorisTargetProbeResult> ProbeTargetAsync(
        DorisSinkConfig sink, TableSyncConfig table, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var statement = DorisLoadSqlWriter.WriteDescribeTable(sink.Database, table.TargetTable);
        try
        {
            var query = await _sqlQuery.QueryAsync(sink, statement, ct);
            return DorisTargetProbe.Evaluate(query, table.Columns);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DorisTargetProbeResult(DorisTargetProbeState.Timeout, "target_probe_timeout", [], []);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new DorisTargetProbeResult(DorisTargetProbeState.Unknown, "target_probe_failed", [], []);
        }
    }

    public sealed record DorisCompressionProbeOutcome(
        DorisCompressionEvidence? Evidence, string? ErrorCode, DorisSqlFailureKind Failure);

    /// <summary>
    /// SHOW BACKENDS based capability probe. Every backend is required to report the same proven
    /// algorithm or Auto falls back to None; no version is assumed from a single FE or connection.
    /// </summary>
    public async Task<DorisCompressionProbeOutcome> ProbeCompressionCapabilityAsync(
        DorisSinkConfig sink,
        Func<string?, DorisCompressionNodeSupport>? resolveSupport = null,
        DateTimeOffset? observedAtUtc = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var observed = observedAtUtc ?? DateTimeOffset.UtcNow;
        DorisSqlQueryResult query;
        try
        {
            query = await _sqlQuery.QueryAsync(sink, DorisLoadSqlWriter.WriteShowBackends(), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(null, "compression_probe_unavailable", DorisSqlFailureKind.Timeout);
        }

        if (!query.IsSuccess)
        {
            var forbidden = query.Failure is DorisSqlFailureKind.PermissionDenied
                or DorisSqlFailureKind.AuthenticationFailed;
            if (forbidden)
            {
                var denied = new DorisCompressionEvidence(sink.ClusterId ?? string.Empty, string.Empty,
                    ProbePermitted: false, Nodes: [], observed);
                return new(denied, "compression_probe_forbidden", query.Failure);
            }

            return new(null, "compression_probe_unavailable", query.Failure);
        }

        var evidence = DorisCompressionProbe.FromBackendRows(sink.ClusterId ?? string.Empty, probePermitted: true,
            observed, query.Rows, resolveSupport);
        return new(evidence, null, DorisSqlFailureKind.None);
    }

    private static (string? Value, bool Invalid) NormalizeTransactionId(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return (null, false);
        }

        var text = raw.Trim();
        if (text.Length == 0 || text.Length > 20 ||
            !ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed == 0)
        {
            return (null, true);
        }

        return (text, false);
    }

    private static async Task<(bool TooLarge, string Text)> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, ct);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > MaxResponseBytes)
            {
                return (true, string.Empty);
            }

            buffer.Write(chunk, 0, read);
        }

        return (false, Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    private static BatchTransportOutcome BuildOutcome(
        StreamLoadResult receipt,
        DorisDiagnosticCollector collector,
        BatchEvidenceSource source,
        CompressionKind? compression,
        int? httpStatus = null,
        string? transactionId = null,
        bool transactionIdInvalid = false,
        string? remoteState = null,
        bool requestRejected = false,
        bool redirectRejected = false,
        int redirectCount = 0,
        bool errorUrlReturned = false,
        long? loadBytes = null,
        IReadOnlyList<string>? remoteErrorCodes = null,
        string? errorCodeOverride = null,
        bool? ambiguousOverride = null)
    {
        return new BatchTransportOutcome
        {
            Receipt = receipt,
            HttpStatus = httpStatus,
            TransactionId = transactionId,
            RemoteStateRaw = remoteState,
            IsAmbiguous = ambiguousOverride ?? receipt.State is LoadState.Pending or LoadState.Committed,
            RequestRejected = requestRejected,
            CountsVerified = DorisTransportEvidenceRules.CountsObserved(receipt),
            RedirectRejected = redirectRejected,
            ErrorCode = errorCodeOverride ?? collector.FirstErrorCode,
            FirstErrorRef = collector.FirstErrorRef,
            Rows = RowsOf(receipt),
            Source = source
        };
    }

    private static BatchRowCounts? RowsOf(StreamLoadResult receipt)
    {
        if (!receipt.LoadedRows.HasValue && !receipt.FilteredRows.HasValue &&
            !receipt.TotalRows.HasValue && !receipt.UnselectedRows.HasValue)
        {
            return null;
        }

        return new BatchRowCounts
        {
            LoadedRows = receipt.LoadedRows,
            FilteredRows = receipt.FilteredRows,
            TotalRows = receipt.TotalRows,
            UnselectedRows = receipt.UnselectedRows
        };
    }

    private static CancellationTokenSource CreateDeadline(DorisSinkConfig sink, CancellationToken ct)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(sink.HttpTimeoutSeconds, 1, 259200)));
        return deadline;
    }

    private static bool HasCounts(StreamLoadResult receipt) =>
        receipt.LoadedRows.HasValue && receipt.FilteredRows.HasValue;

    private static StreamLoadResult UnknownReceipt(string label, string? message, string confirmedBy = "get_load_state") =>
        new(label, "UNKNOWN", null, null, 0, message, LoadState.Pending, ConfirmedBy: confirmedBy);

    private static bool IsAmbiguousTransportError(Exception ex) =>
        ex is HttpRequestException or OperationCanceledException or IOException or JsonException or TimeoutException;

    public static string? ParseLoadStateResponse(string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (root.TryGetProperty("code", out var code))
        {
            var zero = code.ValueKind switch
            {
                JsonValueKind.Number => code.TryGetInt64(out var numeric) && numeric == 0,
                JsonValueKind.String => long.TryParse(code.GetString(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var text) && text == 0,
                _ => false
            };
            if (!zero)
            {
                return null;
            }
        }

        if (root.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String)
        {
            return state.GetString();
        }

        return root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
            ? data.GetString()
            : null;
    }

    private static HttpRequestMessage BuildStreamLoadRequest(
        string url,
        string username,
        string password,
        TableSyncConfig table,
        ReadOnlyMemory<byte> payload,
        string label,
        CompressionKind compression,
        string? temporaryPartitionName)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, url);
        var authBytes = Encoding.UTF8.GetBytes($"{username}:{password}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(authBytes));
        request.Headers.ExpectContinue = true;

        request.Headers.TryAddWithoutValidation("label", label);
        request.Headers.TryAddWithoutValidation("format", "csv");
        request.Headers.TryAddWithoutValidation("column_separator", "\\x01");
        request.Headers.TryAddWithoutValidation("line_delimiter", "\\x02");
        request.Headers.TryAddWithoutValidation("merge_type", "MERGE");
        request.Headers.TryAddWithoutValidation("strict_mode", "true");
        request.Headers.TryAddWithoutValidation("max_filter_ratio", "0");
        var mapping = DorisLoadSqlWriter.WriteMergeHeaders(table.Columns);
        request.Headers.TryAddWithoutValidation("columns", mapping.Columns);
        request.Headers.TryAddWithoutValidation("delete", mapping.DeleteCondition);

        if (compression == CompressionKind.Gzip)
        {
            request.Headers.TryAddWithoutValidation("compress_type", "gz");
        }
        else if (compression == CompressionKind.Zstd)
        {
            request.Headers.TryAddWithoutValidation("compress_type", "zstd");
        }

        if (!string.IsNullOrWhiteSpace(temporaryPartitionName))
        {
            request.Headers.TryAddWithoutValidation(
                "temporary_partitions", NameGuard.ValidateIdentifier(temporaryPartitionName, "temporary partition"));
        }

        request.Content = new ReadOnlyMemoryContent(payload);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return request;
    }
}
