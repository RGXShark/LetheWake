using LetheWake.Contracts;

namespace LetheWake.Core.Planning;

/// <summary>Outcome class of comparing a persisted binding reference with the current snapshot binding.</summary>
public enum ExecutionBindingVerdict
{
    /// <summary>Every supplied persisted field equals the current binding (same snapshot origin).</summary>
    Same = 0,
    /// <summary>The reference does not prove identity (legacy work or missing fields). Verify before any automatic action.</summary>
    Review = 1,
    /// <summary>At least one supplied persisted field contradicts the current binding. Block automatic work.</summary>
    Mismatch = 2
}

/// <summary>A conservative, machine-readable comparison result (never a permission to resend by itself).</summary>
public sealed record ExecutionBindingCheck
{
    public required ExecutionBindingVerdict Verdict { get; init; }
    /// <summary>One of <see cref="ExecutionBindingCodes"/>.</summary>
    public required string Code { get; init; }

    public bool IsSame => Verdict == ExecutionBindingVerdict.Same;
    public bool NeedsReview => Verdict == ExecutionBindingVerdict.Review;
    public bool IsMismatch => Verdict == ExecutionBindingVerdict.Mismatch;

    public static ExecutionBindingCheck Same() => new()
    {
        Verdict = ExecutionBindingVerdict.Same,
        Code = ExecutionBindingCodes.Same
    };

    public static ExecutionBindingCheck Review(string code) => new()
    {
        Verdict = ExecutionBindingVerdict.Review,
        Code = code
    };

    public static ExecutionBindingCheck Mismatch(string code) => new()
    {
        Verdict = ExecutionBindingVerdict.Mismatch,
        Code = code
    };
}

/// <summary>Machine codes returned by <see cref="ExecutionBindingRules.Check"/> (stable, language-neutral).</summary>
public static class ExecutionBindingCodes
{
    /// <summary>The persisted reference equals the current snapshot binding.</summary>
    public const string Same = "execution_binding_same";
    /// <summary>Persisted project name or pipeline id differs: a different logical pipeline.</summary>
    public const string PipelineMismatch = "execution_binding_pipeline_mismatch";
    /// <summary>Persisted MappingHash differs (other mapping, other config snapshot, or another directory).</summary>
    public const string MappingMismatch = "execution_binding_mapping_mismatch";
    /// <summary>Persisted TargetKey differs (a different physical target).</summary>
    public const string TargetKeyMismatch = "execution_binding_target_key_mismatch";
    /// <summary>Persisted target instance/database/table/scope kind/scope differs from the current expected target.</summary>
    public const string TargetScopeMismatch = "execution_binding_target_scope_mismatch";
    /// <summary>The persisted reference lacks required fields; it cannot prove the binding.</summary>
    public const string ReferenceIncomplete = "execution_binding_reference_incomplete";
    /// <summary>The persisted reference uses an unsupported format version.</summary>
    public const string ReferenceFormatUnsupported = "execution_binding_reference_format_unsupported";
    /// <summary>Legacy persisted work carries no MappingHash: it must be verified before any clean-first-write assumption.</summary>
    public const string LegacyUnverified = "execution_binding_legacy_unverified";
}

/// <summary>
/// The persisted portion of a binding used for a reload / recovery comparison. Values are copied from
/// persisted state (checkpoint, open batch, committed evidence) and are only ever compared <b>against</b> the
/// current <see cref="ExecutionPlanBinding"/>; they never become a source of an expected identity or target.
/// Missing nullable members mean "not persisted here" and are skipped; core fields must be present.
/// </summary>
public sealed record ExecutionBindingReference
{
    public string? ProjectName { get; init; }
    public string? PipelineId { get; init; }
    public string? MappingHash { get; init; }
    public string? TargetKey { get; init; }
    /// <summary>Persisted plugin-native target scope (or a previously stored canonical scope); optional.</summary>
    public string? TargetScope { get; init; }
    public string? TargetInstance { get; init; }
    public string? TargetDatabase { get; init; }
    public string? TargetTable { get; init; }
    public BatchEvidenceTargetScopeKind? TargetScopeKind { get; init; }
    public int FormatVersion { get; init; } = 1;

    /// <summary>Reference carrying the four identity fields persisted by <see cref="PipelineIdentity"/>.</summary>
    public static ExecutionBindingReference FromIdentity(PipelineIdentity identity)
    {
        ArgumentNullException.ThrowIfNull(identity);
        return new ExecutionBindingReference
        {
            ProjectName = identity.ProjectName,
            PipelineId = identity.PipelineId,
            MappingHash = identity.MappingHash,
            TargetKey = identity.TargetKey
        };
    }

    /// <summary>Reference carrying the expected-target fields persisted for a batch or evidence row.</summary>
    public static ExecutionBindingReference FromTarget(BatchEvidenceTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return new ExecutionBindingReference
        {
            TargetKey = target.TargetKey,
            TargetScope = target.TargetScope,
            TargetInstance = target.TargetInstance,
            TargetDatabase = target.TargetDatabase,
            TargetTable = target.TargetTable,
            TargetScopeKind = target.TargetScopeKind
        };
    }

    /// <summary>Reference carrying both the persisted identity and the persisted target fields.</summary>
    public static ExecutionBindingReference FromIdentity(PipelineIdentity identity, BatchEvidenceTarget target) =>
        FromIdentity(identity) with
        {
            TargetScope = target.TargetScope,
            TargetInstance = target.TargetInstance,
            TargetDatabase = target.TargetDatabase,
            TargetTable = target.TargetTable,
            TargetScopeKind = target.TargetScopeKind
        };

    /// <summary>
    /// Reference from a persisted evidence observation. This is a comparison value only; it is never used to
    /// derive the expected target (that is always the current <see cref="ExecutionPlanBinding.ExpectedTarget"/>).
    /// </summary>
    public static ExecutionBindingReference FromEvidence(BatchEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return new ExecutionBindingReference
        {
            ProjectName = evidence.ProjectName,
            PipelineId = evidence.PipelineId,
            MappingHash = evidence.MappingHash,
            TargetKey = evidence.TargetKey,
            TargetInstance = evidence.TargetInstance,
            TargetDatabase = evidence.TargetDatabase,
            TargetTable = evidence.TargetTable
        };
    }

    /// <summary>Reference from a legacy checkpoint row (MappingHash/PipelineId may be absent for legacy rows).</summary>
    public static ExecutionBindingReference FromCheckpoint(string projectName, CheckpointReference checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        return new ExecutionBindingReference
        {
            ProjectName = projectName,
            PipelineId = checkpoint.PipelineId,
            MappingHash = checkpoint.MappingHash
        };
    }
}

/// <summary>
/// Pure comparison rule for W1-01 reload checks. Callers must not treat <see cref="ExecutionBindingVerdict.Review"/>
/// or <see cref="ExecutionBindingVerdict.Mismatch"/> as a clean first write: block automatic work and keep the
/// old work for verification. A <see cref="ExecutionBindingVerdict.Same"/> verdict says only that the supplied
/// persisted reference belongs to the current snapshot binding; it is not an authorisation to resend.
/// </summary>
public static class ExecutionBindingRules
{
    /// <summary>
    /// Compares a persisted binding reference with the current binding. The current binding is the only source
    /// of expected values: a supplied persisted field that differs is a mismatch (never "fixed up" from the
    /// other side); a core field that is missing is a review (legacy work must be verified).
    /// </summary>
    public static ExecutionBindingCheck Check(ExecutionBindingReference? persisted, ExecutionPlanBinding? current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (persisted is null)
        {
            return ExecutionBindingCheck.Review(ExecutionBindingCodes.ReferenceIncomplete);
        }

        if (persisted.FormatVersion != 1)
        {
            return ExecutionBindingCheck.Review(ExecutionBindingCodes.ReferenceFormatUnsupported);
        }

        if (IsBlank(persisted.ProjectName) || IsBlank(persisted.PipelineId))
        {
            return ExecutionBindingCheck.Review(ExecutionBindingCodes.ReferenceIncomplete);
        }

        if (IsBlank(persisted.MappingHash))
        {
            return ExecutionBindingCheck.Review(ExecutionBindingCodes.LegacyUnverified);
        }

        var identity = current.Identity;
        if (!string.Equals(persisted.ProjectName, identity.ProjectName, StringComparison.Ordinal) ||
            !string.Equals(persisted.PipelineId, identity.PipelineId, StringComparison.Ordinal))
        {
            return ExecutionBindingCheck.Mismatch(ExecutionBindingCodes.PipelineMismatch);
        }

        if (!string.Equals(persisted.MappingHash, identity.MappingHash, StringComparison.Ordinal))
        {
            return ExecutionBindingCheck.Mismatch(ExecutionBindingCodes.MappingMismatch);
        }

        if (!IsBlank(persisted.TargetKey) &&
            !string.Equals(persisted.TargetKey, identity.TargetKey, StringComparison.Ordinal))
        {
            return ExecutionBindingCheck.Mismatch(ExecutionBindingCodes.TargetKeyMismatch);
        }

        var target = current.ExpectedTarget;
        if (persisted.TargetScopeKind is { } kind && kind != target.TargetScopeKind)
        {
            return ExecutionBindingCheck.Mismatch(ExecutionBindingCodes.TargetScopeMismatch);
        }

        if (persisted.TargetInstance is not null &&
            !string.Equals(persisted.TargetInstance, target.TargetInstance, StringComparison.Ordinal))
        {
            return ExecutionBindingCheck.Mismatch(ExecutionBindingCodes.TargetScopeMismatch);
        }

        if (persisted.TargetDatabase is not null &&
            !string.Equals(persisted.TargetDatabase, target.TargetDatabase, StringComparison.Ordinal))
        {
            return ExecutionBindingCheck.Mismatch(ExecutionBindingCodes.TargetScopeMismatch);
        }

        if (persisted.TargetTable is not null &&
            !string.Equals(persisted.TargetTable, target.TargetTable, StringComparison.Ordinal))
        {
            return ExecutionBindingCheck.Mismatch(ExecutionBindingCodes.TargetScopeMismatch);
        }

        if (persisted.TargetScope is not null &&
            !string.Equals(persisted.TargetScope, current.TargetScope, StringComparison.Ordinal))
        {
            return ExecutionBindingCheck.Mismatch(ExecutionBindingCodes.TargetScopeMismatch);
        }

        return ExecutionBindingCheck.Same();
    }

    private static bool IsBlank(string? value) => string.IsNullOrWhiteSpace(value);
}