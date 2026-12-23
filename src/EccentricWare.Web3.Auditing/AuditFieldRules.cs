using System.Collections.Immutable;
using System.Text;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// The allowlist for every string an audit event accepts. Messages name the parameter and the rule but never echo
/// the rejected value, so a rejected secret does not reach an exception message or a log.
/// </summary>
internal static class AuditFieldRules
{
    internal const int MaxIdentifierUtf8Bytes = 64;
    internal const int MaxCodeLength = 48;
    internal const int MaxCodesPerList = 16;
    internal const int MaxEvidenceReferences = 8;

    // A run of this many hex digits or more looks like an address, hash, key or signature and is rejected.
    private const int MinRejectedHexRun = 40;

    // Case-insensitive markers of credentials. A backstop behind the character allowlist, not a complete filter.
    private static readonly string[] SensitiveMarkers =
    [
        "password", "passwd", "secret", "apikey", "api_key", "api-key", "bearer", "authorization",
        "mnemonic", "privatekey", "private_key", "private-key", "seedphrase", "seed_phrase", "seed-phrase",
    ];

    /// <summary>Validates a required identifier: letters and digits of any script, plus '_', '-', '.', ':'; first character a letter or digit; at most 64 UTF-8 bytes.</summary>
    internal static string RequiredIdentifier(string? value, string paramName)
    {
        ArgumentNullException.ThrowIfNull(value, paramName);
        CheckIdentifier(value, paramName);
        return value;
    }

    /// <summary>Validates an optional identifier. <see langword="null"/> is absent; an empty string is invalid.</summary>
    internal static string? OptionalIdentifier(string? value, string paramName)
    {
        if (value is null)
        {
            return null;
        }

        CheckIdentifier(value, paramName);
        return value;
    }

    /// <summary>Validates a bounded list of identifiers or ASCII codes. Rejects null elements, duplicates and too many elements.</summary>
    internal static ImmutableArray<string> List(ReadOnlySpan<string> values, string paramName, int maxCount, bool asciiCodes)
    {
        if (values.Length == 0)
        {
            return ImmutableArray<string>.Empty;
        }

        if (values.Length > maxCount)
        {
            throw new ArgumentException("Too many elements.", paramName);
        }

        for (int i = 0; i < values.Length; i++)
        {
            string? item = values[i];
            if (item is null)
            {
                throw new ArgumentException("An element is null.", paramName);
            }

            if (asciiCodes)
            {
                CheckCode(item, paramName);
            }
            else
            {
                CheckIdentifier(item, paramName);
            }

            for (int j = 0; j < i; j++)
            {
                if (string.Equals(values[j], item, StringComparison.Ordinal))
                {
                    throw new ArgumentException("Duplicate element.", paramName);
                }
            }
        }

        return [.. values];
    }

    private static void CheckIdentifier(string value, string paramName)
    {
        if (value.Length == 0)
        {
            throw new ArgumentException("Must not be empty.", paramName);
        }

        // Every UTF-16 unit encodes to at least one UTF-8 byte, so a longer string is certainly too long.
        if (value.Length > MaxIdentifierUtf8Bytes)
        {
            throw new ArgumentException("Too long.", paramName);
        }

        int bytes = 0;
        bool first = true;

        // An unpaired surrogate enumerates as U+FFFD, which is not a letter, so it fails the allowlist below.
        foreach (Rune rune in value.EnumerateRunes())
        {
            bool letterOrDigit = Rune.IsLetterOrDigit(rune);
            bool joiner = rune.Value is '_' or '-' or '.' or ':';
            if (!letterOrDigit && (first || !joiner))
            {
                throw new ArgumentException("Contains a character outside the allowlist.", paramName);
            }

            bytes += rune.Utf8SequenceLength;
            first = false;
        }

        if (bytes > MaxIdentifierUtf8Bytes)
        {
            throw new ArgumentException("Too long.", paramName);
        }

        CheckNotSensitive(value, paramName);
    }

    private static void CheckCode(string value, string paramName)
    {
        if (value.Length == 0)
        {
            throw new ArgumentException("Must not be empty.", paramName);
        }

        if (value.Length > MaxCodeLength)
        {
            throw new ArgumentException("Too long.", paramName);
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool alphanumeric = char.IsAsciiLetterOrDigit(c);
            bool joiner = c is '_' or '-' or '.' or ':';
            if (!alphanumeric && (i == 0 || !joiner))
            {
                throw new ArgumentException("Contains a character outside the ASCII code allowlist.", paramName);
            }
        }

        CheckNotSensitive(value, paramName);
    }

    private static void CheckNotSensitive(string value, string paramName)
    {
        int run = 0;
        for (int i = 0; i < value.Length; i++)
        {
            run = char.IsAsciiHexDigit(value[i]) ? run + 1 : 0;
            if (run >= MinRejectedHexRun)
            {
                throw new ArgumentException("Looks like an address, hash, key or signature.", paramName);
            }
        }

        for (int i = 0; i < SensitiveMarkers.Length; i++)
        {
            if (value.Contains(SensitiveMarkers[i], StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Looks like a credential.", paramName);
            }
        }
    }
}
