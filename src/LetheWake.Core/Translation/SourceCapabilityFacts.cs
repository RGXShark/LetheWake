using LetheWake.Contracts;

namespace LetheWake.Core.Translation;

/// <summary>
/// Open / read-only state of the source database. Unknown is the default and never proves that
/// the source is writable. The database role enum itself is the frozen
/// <see cref="LetheWake.Contracts.SourceDatabaseRole"/> contract shared with 05-C2.
/// </summary>
public enum SourceOpenMode
{
    Unknown = 0,
    ReadWrite = 1,
    ReadOnly = 2,
    ReadOnlyWithApply = 3,
    Mounted = 4
}

/// <summary>
/// Role, open mode and Data Guard apply lag facts observed on the source. Every field is an
/// observation, never an inference from configuration. <see cref="Unknown"/> is the fail-closed
/// default (role unknown, open mode unknown, lag unknown).
/// </summary>
public sealed record SourceRoleFacts
{
    public static SourceRoleFacts Unknown { get; } = new();

    public SourceDatabaseRole Role { get; init; } = SourceDatabaseRole.Unknown;
    public SourceOpenMode OpenMode { get; init; } = SourceOpenMode.Unknown;

    /// <summary>
    /// Measured Data Guard apply lag. <c>null</c> means the lag could not be measured
    /// (for example the account cannot read V$DATAGUARD_STATS); it is never guessed as zero.
    /// </summary>
    public TimeSpan? ApplyLag { get; init; }

    /// <summary>Machine-readable reason when a fact stayed unknown (for example ora_00942_permission_denied).</summary>
    public string? UnknownReason { get; init; }

    /// <summary>True when a permission/visibility error (ORA-00942 / ORA-01031 / ORA-01039) prevented observation.</summary>
    public bool PermissionDenied { get; init; }

    public bool IsPrimary => Role == SourceDatabaseRole.Primary;
    public bool IsPhysicalStandby => Role == SourceDatabaseRole.PhysicalStandby;

    public bool IsReadOnly =>
        OpenMode is SourceOpenMode.ReadOnly or SourceOpenMode.ReadOnlyWithApply or SourceOpenMode.Mounted;

    public bool IsVerified => Role != SourceDatabaseRole.Unknown && OpenMode != SourceOpenMode.Unknown;
}

/// <summary>
/// Source-side facts about one Oracle materialized view log. The record only describes what the
/// data dictionary / MLOG columns actually show; it does not decide a target type or watermark.
/// </summary>
public sealed record OracleMlogFacts
{
    public static OracleMlogFacts Unknown { get; } = new();

    public string? TableName { get; init; }

    /// <summary>True only when a row was actually returned from the MLOG metadata dictionary view.</summary>
    public bool MetadataFound { get; init; }

    /// <summary>ALL_MVIEW_LOGS.SEQUENCE = 'YES' (extra SEQUENCE$$ ordering column was requested).</summary>
    public bool? SequenceEnabled { get; init; }

    /// <summary>ALL_MVIEW_LOGS.PRIMARY_KEY = 'YES'.</summary>
    public bool? PrimaryKeyEnabled { get; init; }

    /// <summary>ALL_MVIEW_LOGS.ROWIDS = 'YES'.</summary>
    public bool? RowIdsEnabled { get; init; }

    /// <summary>Columns that actually exist on the MLOG table (from ALL_TAB_COLUMNS / USER_TAB_COLUMNS).</summary>
    public IReadOnlyList<string> Columns { get; init; } = [];

    /// <summary>MIN/MAX/COUNT of SEQUENCE$$ when the bounds query was readable; null otherwise.</summary>
    public long? MinimumSequence { get; init; }
    public long? MaximumSequence { get; init; }
    public long? RowCount { get; init; }

    public string? UnknownReason { get; init; }

    public bool HasSequenceColumn => HasColumn("SEQUENCE$$");
    public bool HasDmlTypeColumn => HasColumn("DMLTYPE$$");
    public bool HasOldNewColumn => HasColumn("OLD_NEW$$");
    public bool HasSnapTimeColumn => HasColumn("SNAPTIME$$");
    public bool HasXidColumn => HasColumn("XID$$");
    public bool HasChangeVectorColumn => HasColumn("CHANGE_VECTOR$$");

    /// <summary>
    /// Ordered, sequence-addressable CDC is usable only when the metadata record was found, the
    /// SEQUENCE switch is explicitly YES and the SEQUENCE$$ column is actually present. A missing
    /// SEQUENCE$$ or an unknown switch can never be treated as an ordered log. No unsequenced CDC
    /// fallback is offered.
    /// </summary>
    public bool IsOrderedCdcUsable =>
        MetadataFound && SequenceEnabled == true && HasSequenceColumn && HasDmlTypeColumn;

    public bool HasColumn(string name) =>
        Columns.Any(column => string.Equals(column, name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Source-side capability facts for one Oracle -> LetheWake table mapping. This is the output of
/// the offline-testable probe: it contains observations only (columns, primary keys, MLOG facts,
/// database role). Unknown facts are represented by null / Unknown and are never guessed as safe.
/// </summary>
public sealed record OracleSourceCapability
{
    public string? Schema { get; init; }
    public string Table { get; init; } = string.Empty;
    public IReadOnlyList<string> Columns { get; init; } = [];
    public IReadOnlyList<string> PrimaryKeyColumns { get; init; } = [];
    public OracleMlogFacts Mlog { get; init; } = OracleMlogFacts.Unknown;
    public SourceRoleFacts Role { get; init; } = SourceRoleFacts.Unknown;
    public IReadOnlyList<string> Unknowns { get; init; } = [];
    public bool PermissionDenied { get; init; }
}