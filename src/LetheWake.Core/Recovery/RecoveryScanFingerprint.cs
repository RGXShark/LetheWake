using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LetheWake.Contracts;

namespace LetheWake.Core.Recovery;

/// <summary>
/// Canonical SHA-256 fingerprints for a recovery scan round. <see cref="ForSet"/> covers the ordered
/// open-batch anchors (label, stage, digest, range, binding and trusted identity/target). <see cref="ForRound"/>
/// additionally covers each snapshot's evidence version: it is only recorded for a fully probed round.
/// </summary>
internal static class RecoveryScanFingerprint
{
    private const string SetDomain = "lethewake.recovery-scan.set.v1";
    private const string RoundDomain = "lethewake.recovery-scan.round.v1";

    public static string ForSet(IReadOnlyList<RecoveryBatchAnchor> anchors)
    {
        ArgumentNullException.ThrowIfNull(anchors);
        var text = new StringBuilder();
        text.Append(SetDomain).Append('\n').Append(anchors.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var anchor in anchors)
        {
            AppendAnchor(text, anchor);
        }

        return Hash(text.ToString());
    }

    public static string ForRound(IReadOnlyList<RecoveryBatchSnapshot> snapshots)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        var text = new StringBuilder();
        text.Append(RoundDomain).Append('\n').Append(snapshots.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var snapshot in snapshots)
        {
            AppendAnchor(text, snapshot.Anchor);
            text.Append(snapshot.EvidenceVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return Hash(text.ToString());
    }

    private static void AppendAnchor(StringBuilder text, RecoveryBatchAnchor anchor)
    {
        var identity = anchor.Identity;
        AppendField(text, identity.ProjectName);
        AppendField(text, identity.PipelineId);
        AppendField(text, identity.MappingHash);
        AppendField(text, identity.TargetKey);
        AppendField(text, identity.TableName);

        var target = anchor.Target;
        AppendField(text, target.TargetKey);
        AppendField(text, target.TargetInstance);
        AppendField(text, target.TargetDatabase);
        AppendField(text, target.TargetTable);
        text.Append(target.FormatVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append(((int)target.TargetScopeKind).ToString(CultureInfo.InvariantCulture)).Append('\n');
        AppendField(text, target.TargetScope);

        AppendField(text, anchor.Label);
        AppendField(text, anchor.Digest);
        AppendField(text, anchor.Binding);
        text.Append(((int)anchor.LocalStage).ToString(CultureInfo.InvariantCulture)).Append('\n');

        var range = anchor.Range;
        AppendField(text, range.Split);
        text.Append(range.Ordinal.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append(range.ExpectedRows.ToString(CultureInfo.InvariantCulture)).Append('\n');
        text.Append(range.SourceRowEnd?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('\n');
        AppendField(text, range.Through);
        AppendField(text, range.TemporaryPartition);
        AppendWatermark(text, range.Boundary);
    }

    private static void AppendWatermark(StringBuilder text, SyncWatermark? watermark)
    {
        if (watermark is null)
        {
            text.Append("-\n");
            return;
        }

        text.Append("+\n");
        AppendField(text, watermark.LastUpdateTime?.ToString("O", CultureInfo.InvariantCulture));
        text.Append(watermark.LastSequence?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('\n');
        AppendField(text, watermark.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture));
        AppendField(text, watermark.SchemaFingerprint);
        text.Append(watermark.AcknowledgeAfterSequence?.ToString(CultureInfo.InvariantCulture) ?? "-").Append('\n');
        AppendField(text, watermark.InitialFloor?.ToString("O", CultureInfo.InvariantCulture));
        AppendField(text, watermark.Position);
        AppendField(text, watermark.PreviousPosition);
        AppendField(text, watermark.OutputFingerprint);
    }

    private static void AppendField(StringBuilder text, string? value)
    {
        if (value is null)
        {
            text.Append("-\n");
            return;
        }

        text.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value).Append('\n');
    }

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}