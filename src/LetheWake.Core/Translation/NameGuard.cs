namespace LetheWake.Core.Translation;

public sealed class NameGuardException : InvalidOperationException
{
    public NameGuardException(string message) : base(message)
    {
    }
}

/// <summary>
/// Strict identifier whitelist inspired by Semevia.PostgreSql NameGuard.
/// Rejects injection characters, quotes, whitespace, semicolons, and invalid lengths before any SQL text exists.
/// </summary>
public static class NameGuard
{
    private const int MaxIdentifierLength = 128;

    public static string ValidateIdentifier(string? identifier, string context = "identifier")
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            throw new NameGuardException($"SQL {context} cannot be empty.");
        }

        if (identifier.Length > MaxIdentifierLength)
        {
            throw new NameGuardException($"SQL {context} '{identifier}' exceeds maximum length {MaxIdentifierLength}.");
        }

        var first = identifier[0];
        if (!(char.IsAsciiLetter(first) || first == '_'))
        {
            throw new NameGuardException($"SQL {context} '{identifier}' must start with an ASCII letter or '_'.");
        }

        for (var i = 1; i < identifier.Length; i++)
        {
            var c = identifier[i];
            // Oracle MLOG$_ tables and system views legitimately contain '$' and '#'.
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '$' or '#'))
            {
                throw new NameGuardException(
                    $"SQL {context} '{identifier}' contains forbidden character '{c}' at index {i}.");
            }
        }

        return identifier;
    }

    public static string QuoteDouble(string? identifier, string context = "identifier")
    {
        var valid = ValidateIdentifier(identifier, context);
        return $"\"{valid}\"";
    }

    public static string QuoteBacktick(string? identifier, string context = "identifier")
    {
        var valid = ValidateIdentifier(identifier, context);
        return $"`{valid}`";
    }
}
