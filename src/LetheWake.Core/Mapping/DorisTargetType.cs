using System.Globalization;
using LetheWake.Contracts;

namespace LetheWake.Core.Mapping;

/// <summary>The shape of a target type text accepted by the W1-F numeric mapping policy.</summary>
public enum DorisTargetKind
{
    Int32,
    Int64,
    Decimal,
    Double,
    Boolean,
    Date,
    DateTime,
    String,
    Varchar
}

/// <summary>Parsed Doris target type text (validated against a small, explicit safe grammar).</summary>
public readonly record struct DorisTargetType(DorisTargetKind Kind, int Precision, int Scale, int Length)
{
    public bool IsInteger => Kind is DorisTargetKind.Int32 or DorisTargetKind.Int64;

    public bool IsNumeric => IsInteger || Kind == DorisTargetKind.Decimal || Kind == DorisTargetKind.Double;

    public CanonicalType? TargetCanonical => Kind switch
    {
        DorisTargetKind.Int32 => LetheWake.Contracts.CanonicalType.Int32,
        DorisTargetKind.Int64 => LetheWake.Contracts.CanonicalType.Int64,
        DorisTargetKind.Decimal => LetheWake.Contracts.CanonicalType.Decimal,
        DorisTargetKind.Double => LetheWake.Contracts.CanonicalType.Double,
        DorisTargetKind.Boolean => LetheWake.Contracts.CanonicalType.Boolean,
        DorisTargetKind.Date => LetheWake.Contracts.CanonicalType.Date,
        DorisTargetKind.DateTime => LetheWake.Contracts.CanonicalType.DateTime,
        DorisTargetKind.String or DorisTargetKind.Varchar => LetheWake.Contracts.CanonicalType.String,
        _ => null
    };

    /// <summary>Canonical target type text as emitted by the W1-F resolver (DECIMAL always has a space).</summary>
    public string Text => Kind switch
    {
        DorisTargetKind.Int32 => "INT",
        DorisTargetKind.Int64 => "BIGINT",
        DorisTargetKind.Decimal => $"DECIMAL({Precision}, {Scale})",
        DorisTargetKind.Double => "DOUBLE",
        DorisTargetKind.Boolean => "BOOLEAN",
        DorisTargetKind.Date => "DATE",
        DorisTargetKind.DateTime => "DATETIME(6)",
        DorisTargetKind.String => "STRING",
        DorisTargetKind.Varchar => $"VARCHAR({Length})",
        _ => throw new InvalidOperationException("doris_target_type_invalid")
    };

    /// <summary>Formatting-insensitive key used to compare two target type spellings.</summary>
    public string Key => Kind switch
    {
        DorisTargetKind.Decimal => $"DECIMAL({Precision},{Scale})",
        DorisTargetKind.Varchar => $"VARCHAR({Length})",
        _ => Text
    };
}

/// <summary>Strict parser for the small set of Doris target type texts W1-F can prove a mapping for.</summary>
public static class DorisTargetTypes
{
    public static bool TryParse(string? text, out DorisTargetType type)
    {
        type = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var open = trimmed.IndexOf('(');
        string head;
        string? args = null;
        if (open >= 0)
        {
            if (!trimmed.EndsWith(')'))
            {
                return false;
            }

            head = trimmed[..open].Trim().ToUpperInvariant();
            args = trimmed[(open + 1)..^1].Trim();
        }
        else
        {
            head = trimmed.ToUpperInvariant();
        }

        switch (head)
        {
            case "INT":
            case "INTEGER":
                if (args is not null) return false;
                type = new DorisTargetType(DorisTargetKind.Int32, 0, 0, 0);
                return true;
            case "BIGINT":
                if (args is not null) return false;
                type = new DorisTargetType(DorisTargetKind.Int64, 0, 0, 0);
                return true;
            case "DECIMAL":
            case "NUMERIC":
                if (!TryReadDecimalArgs(args, out var precision, out var scale)) return false;
                type = new DorisTargetType(DorisTargetKind.Decimal, precision, scale, 0);
                return true;
            case "DOUBLE":
                if (args is not null) return false;
                type = new DorisTargetType(DorisTargetKind.Double, 0, 0, 0);
                return true;
            case "BOOLEAN":
            case "BOOL":
                if (args is not null) return false;
                type = new DorisTargetType(DorisTargetKind.Boolean, 0, 0, 0);
                return true;
            case "DATE":
                if (args is not null) return false;
                type = new DorisTargetType(DorisTargetKind.Date, 0, 0, 0);
                return true;
            case "DATETIME":
                if (args is not null && (!int.TryParse(args, NumberStyles.None, CultureInfo.InvariantCulture, out var p) || p is < 0 or > 6))
                    return false;
                type = new DorisTargetType(DorisTargetKind.DateTime, 6, 0, 0);
                return true;
            case "STRING":
                if (args is not null) return false;
                type = new DorisTargetType(DorisTargetKind.String, 0, 0, 0);
                return true;
            case "VARCHAR":
                if (!int.TryParse(args, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length is < 1 or > 65533)
                    return false;
                type = new DorisTargetType(DorisTargetKind.Varchar, 0, 0, length);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Validates and returns the canonical text for a target type.</summary>
    public static string Normalize(string text) =>
        TryParse(text, out var type) ? type.Text : throw new InvalidOperationException(NumericMappingCodes.InvalidTargetType);

    public static string Key(string text) =>
        TryParse(text, out var type) ? type.Key : text.Trim().ToUpperInvariant();

    private static bool TryReadDecimalArgs(string? args, out int precision, out int scale)
    {
        precision = 0;
        scale = 0;
        if (string.IsNullOrWhiteSpace(args))
        {
            return false;
        }

        var parts = args.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out precision) ||
            precision is < 1 or > 38)
        {
            return false;
        }

        if (parts.Length == 2 &&
            (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out scale) ||
             scale is < 0 or > 38))
        {
            return false;
        }

        return scale <= precision;
    }
}