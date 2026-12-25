using System.Globalization;
using System.Text.Json;
using LetheWake.Contracts;

namespace LetheWake.Sink.Doris;

/// <summary>Stream Load PUT receipt plus facts the frozen StreamLoadResult cannot carry.</summary>
public sealed record DorisParsedLoadResponse
{
    public required StreamLoadResult Receipt { get; init; }
    public string? RemoteStateRaw { get; init; }
    public string? TransactionId { get; init; }
    public bool TransactionIdInvalid { get; init; }
    public string? ErrorCode { get; init; }
    public IReadOnlyList<string> ErrorCodes { get; init; } = [];
    public bool ErrorUrlReturned { get; init; }
    public long? LoadBytes { get; init; }
}

/// <summary>FE get_load_state envelope parsed without promoting msg=success into a commit.</summary>
public sealed record DorisParsedLoadState
{
    public required StreamLoadResult Receipt { get; init; }
    public string? RemoteStateRaw { get; init; }
    public string? TransactionId { get; init; }
    public bool TransactionIdInvalid { get; init; }
    public string? ErrorCode { get; init; }
    public long? LoadBytes { get; init; }
    public bool ValidEnvelope { get; init; }
}

public static class DorisResponseParser
{
    public const string InvalidJsonCode = "load_response_invalid";
    public const string StateUnavailableCode = "load_state_unavailable";

    public static DorisParsedLoadResponse ParseStreamLoad(string fallbackLabel, string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("invalid_load_response");
        }

        var label = ReadString(root, "Label") ?? fallbackLabel;
        var status = ReadString(root, "Status") ?? "UNKNOWN";
        var existing = ReadString(root, "ExistingJobStatus");
        var duplicate = status.Equals("Label Already Exists", StringComparison.OrdinalIgnoreCase);
        var state = status.ToUpperInvariant() switch
        {
            "SUCCESS" => LoadState.Visible,
            "FAIL" => LoadState.Failed,
            "PUBLISH TIMEOUT" => LoadState.Committed,
            "LABEL ALREADY EXISTS" when string.Equals(existing, "FINISHED", StringComparison.OrdinalIgnoreCase)
                => LoadState.Committed,
            _ => LoadState.Pending
        };
        var message = ReadString(root, "Message");
        if (!StringComparer.Ordinal.Equals(label, fallbackLabel))
        {
            state = LoadState.Pending;
            message = "load_label_mismatch";
        }

        var (txnId, txnInvalid) = ReadTransactionId(root);
        var (errorCodes, primary) = ReadErrorCodes(root);
        var loadBytes = ReadCount(root, "LoadBytes");

        // A duplicate PUT's counters describe the duplicate request, not the original batch.
        var receipt = new StreamLoadResult(label, status,
            duplicate ? null : ReadCount(root, "NumberLoadedRows"),
            duplicate ? null : ReadCount(root, "NumberFilteredRows"),
            loadBytes ?? 0, message, state, existing, "stream_load",
            duplicate ? null : ReadCount(root, "NumberTotalRows"),
            duplicate ? null : ReadUnselectedRows(root));

        return new DorisParsedLoadResponse
        {
            Receipt = receipt,
            RemoteStateRaw = status,
            TransactionId = txnId,
            TransactionIdInvalid = txnInvalid,
            ErrorCode = primary,
            ErrorCodes = errorCodes,
            ErrorUrlReturned = HasErrorUrl(root),
            LoadBytes = loadBytes
        };
    }

    public static DorisParsedLoadState ParseLoadState(string fallbackLabel, string jsonBody)
    {
        using var doc = JsonDocument.Parse(jsonBody);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return Unavailable(fallbackLabel, InvalidJsonCode, remoteState: null, validEnvelope: false);
        }

        var code = ReadCount(root, "code");
        var hasCode = TryGet(root, "code", out _);
        var rawState = ReadString(root, "state") ?? ReadString(root, "data");
        var (txnId, txnInvalid) = ReadTransactionId(root);
        if (hasCode && code != 0)
        {
            var parsed = Unavailable(fallbackLabel, "load_state_business_error", rawState, validEnvelope: false);
            return parsed with { TransactionId = txnId, TransactionIdInvalid = txnInvalid };
        }

        if (rawState is null)
        {
            return Unavailable(fallbackLabel, StateUnavailableCode, null, validEnvelope: false)
                with { TransactionId = txnId, TransactionIdInvalid = txnInvalid };
        }

        var reportedLabel = ReadString(root, "Label") ?? ReadString(root, "label");
        if (reportedLabel is not null && !StringComparer.Ordinal.Equals(fallbackLabel, reportedLabel))
        {
            return Unavailable(fallbackLabel, "load_state_label_mismatch", rawState, validEnvelope: false)
                with { TransactionId = txnId, TransactionIdInvalid = txnInvalid };
        }

        var state = rawState.ToUpperInvariant() switch
        {
            "VISIBLE" => LoadState.Visible,
            "COMMITTED" => LoadState.Committed,
            "ABORTED" => LoadState.Failed,
            _ => LoadState.Pending
        };
        var loadBytes = ReadCount(root, "LoadBytes");
        var receipt = new StreamLoadResult(fallbackLabel, rawState,
            ReadCount(root, "NumberLoadedRows"), ReadCount(root, "NumberFilteredRows"), loadBytes ?? 0,
            ReadString(root, "msg") ?? ReadString(root, "Message"), state, ConfirmedBy: "get_load_state",
            TotalRows: ReadCount(root, "NumberTotalRows"), UnselectedRows: ReadUnselectedRows(root));

        return new DorisParsedLoadState
        {
            Receipt = receipt,
            RemoteStateRaw = rawState,
            TransactionId = txnId,
            TransactionIdInvalid = txnInvalid,
            LoadBytes = loadBytes,
            ValidEnvelope = true
        };
    }

    /// <summary>Raw remote status text is kept verbatim; only a separate lookup enum is normalized.</summary>
    public static LoadState MapRemoteState(string? raw) => raw?.ToUpperInvariant() switch
    {
        "VISIBLE" => LoadState.Visible,
        "COMMITTED" => LoadState.Committed,
        "ABORTED" => LoadState.Failed,
        _ => LoadState.Pending
    };

    private static DorisParsedLoadState Unavailable(string label, string code, string? remoteState, bool validEnvelope) =>
        new()
        {
            Receipt = new StreamLoadResult(label, remoteState ?? "UNKNOWN", null, null, 0, code,
                LoadState.Pending, ConfirmedBy: "get_load_state"),
            RemoteStateRaw = remoteState,
            ErrorCode = code,
            ValidEnvelope = validEnvelope
        };

    internal static (string? TransactionId, bool Invalid) ReadTransactionId(JsonElement root)
    {
        foreach (var name in new[] { "TxnId", "TxnID", "TransactionId", "TransactionID" })
        {
            if (!TryGet(root, name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            string? raw = value.ValueKind switch
            {
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.String => value.GetString()?.Trim(),
                _ => null
            };

            if (string.IsNullOrEmpty(raw))
            {
                return (null, true);
            }

            if (raw.Length > 20 || !ulong.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                || parsed == 0)
            {
                return (null, true);
            }

            return (raw, false);
        }

        return (null, false);
    }

    private static (IReadOnlyList<string> All, string? Primary) ReadErrorCodes(JsonElement root)
    {
        var codes = new List<string>();
        foreach (var name in new[] { "ErrorCode", "ErrorCodes" })
        {
            if (!TryGet(root, name, out var value))
            {
                continue;
            }

            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    AddCodes(codes, value.GetString());
                    break;
                case JsonValueKind.Number:
                    AddCodes(codes, value.GetRawText());
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            AddCodes(codes, item.GetString());
                        }
                        else if (item.ValueKind == JsonValueKind.Number)
                        {
                            AddCodes(codes, item.GetRawText());
                        }
                    }

                    break;
            }
        }

        // Some Doris messages embed [E-1101] without an ErrorCode field.
        var message = ReadString(root, "Message");
        if (!string.IsNullOrEmpty(message))
        {
            for (var i = 0; i + 3 < message.Length; i++)
            {
                if (message[i] == 'E' && message[i + 1] == '-' &&
                    char.IsAsciiDigit(message[i + 2]))
                {
                    var end = i + 2;
                    while (end < message.Length && char.IsAsciiDigit(message[end])) end++;
                    AddCode(codes, message[i..end]);
                    i = end - 1;
                }
            }
        }

        return (codes, codes.Count > 0 ? codes[0] : null);
    }

    private static void AddCodes(List<string> codes, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        foreach (var part in text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            AddCode(codes, part);
        }
    }

    private static void AddCode(List<string> codes, string code)
    {
        if (code.Length is > 0 and <= 64 && !codes.Contains(code, StringComparer.Ordinal))
        {
            codes.Add(code);
        }
    }

    private static bool HasErrorUrl(JsonElement root)
    {
        foreach (var name in new[] { "ErrorURL", "ErrorUrl" })
        {
            if (TryGet(root, name, out var value) && value.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(value.GetString()))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGet(JsonElement root, string name, out JsonElement value)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadString(JsonElement root, string field) =>
        TryGet(root, field, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() : null;

    private static long? ReadCount(JsonElement root, string field)
    {
        if (!TryGet(root, field, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var textNumber) => textNumber,
            _ => null
        };
    }

    private static long? ReadUnselectedRows(JsonElement root) =>
        ReadCount(root, "NumberUnselectedRows") ?? ReadCount(root, "NumberUnSelectedRows");
}
