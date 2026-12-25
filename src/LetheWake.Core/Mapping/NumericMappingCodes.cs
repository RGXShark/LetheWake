namespace LetheWake.Core.Mapping;

/// <summary>
/// Machine-readable codes used by the W1-F numeric mapping policy (in addition to the
/// shared <see cref="LetheWake.Contracts.MappingResolutionCodes"/> values).
/// </summary>
public static class NumericMappingCodes
{
    /// <summary>An unconstrained Oracle NUMBER (precision and scale both unknown) needs an explicit operator plan.</summary>
    public const string UnconstrainedNumber = "mapping_unconstrained_number_requires_confirmation";

    /// <summary>Precision is unknown: the maximum integer digit count cannot be proven for a fixed target.</summary>
    public const string UnconstrainedIntegerDigits = "mapping_unconstrained_integer_digits_unverified";

    /// <summary>Precision is known but scale was not stated by the source; cannot infer it from zero.</summary>
    public const string NumberScaleUnstated = "mapping_number_scale_unstated";

    /// <summary>Precision exceeds the 38 digit Doris DECIMAL limit.</summary>
    public const string PrecisionExceedsLimit = "mapping_number_precision_exceeds_limit";

    /// <summary>Scale exceeds the 38 digit Doris DECIMAL limit.</summary>
    public const string ScaleExceedsLimit = "mapping_number_scale_exceeds_limit";

    /// <summary>A negative scale widens the integer part beyond 38 digits.</summary>
    public const string NegativeScaleExceedsLimit = "mapping_negative_scale_precision_exceeds_limit";

    /// <summary>The precision/scale pair reported by the source is not a valid Oracle/Doris decimal shape.</summary>
    public const string InvalidPrecisionScale = "mapping_number_precision_scale_invalid";

    /// <summary>An explicit override carries a target type text that is not an accepted Doris type.</summary>
    public const string InvalidTargetType = "mapping_invalid_target_type";

    /// <summary>An explicit override was confirmed but has no target type/dimension to apply.</summary>
    public const string MissingOverrideTarget = "mapping_override_target_missing";

    /// <summary>An explicit override was marked confirmed without the mandatory non-blank reason.</summary>
    public const string ConfirmationReasonRequired = "mapping_confirmation_reason_required";

    /// <summary>An explicit override exists but has not been confirmed by the operator.</summary>
    public const string OverrideNotConfirmed = "mapping_override_not_confirmed";

    /// <summary>Runtime value does not fit the numeric mapping decision (would round, truncate or overflow).</summary>
    public const string ValueOutOfRange = "mapping_value_out_of_range";

    /// <summary>Runtime numeric value has more fraction digits than the target DECIMAL scale.</summary>
    public const string ValueScaleExceeded = "mapping_value_scale_exceeded";

    /// <summary>Runtime value is not a finite number and cannot be streamed into a Doris numeric column.</summary>
    public const string NonFiniteValue = "mapping_value_not_finite";

    /// <summary>Total requested digit count exceeds the Doris DECIMAL(38, s) capacity.</summary>
    public const string DecimalDigitLimit = "mapping_decimal_precision_exceeds_limit";
}