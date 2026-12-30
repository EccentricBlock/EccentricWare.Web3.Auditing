using System.Collections.Immutable;
using System.Runtime.InteropServices;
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

    // U+212B ANGSTROM SIGN is not in NFC, so a runtime that can normalise reports false for it. Invariant globalization mode
    // reports true for everything, which means the NFC check cannot be trusted there.
    private static readonly bool NormalizationIsEnforceable = !"\u212B".IsNormalized(NormalizationForm.FormC);

    // A run of this many hex digits or more looks like an address, hash, key or signature and is rejected. A single separator
    // (- : . _) between hex digits does not break a run and is not counted.
    private const int MinRejectedHexRun = 40;

    // Case-insensitive markers of credentials, applied to identifiers and references only, never to codes. A typo guard behind
    // the character allowlist, not a security control and not a complete filter.
    private static readonly string[] SensitiveMarkers =
    [
        "password", "passwd", "secret", "apikey", "api_key", "api-key", "bearer", "authorization",
        "mnemonic", "privatekey", "private_key", "private-key", "seedphrase", "seed_phrase", "seed-phrase",
    ];

    /// <summary>
    /// Validates a required identifier: Unicode letters (L*) and decimal digits (Nd) plus '_', '-', '.', ':'; the first character a letter
    /// or digit; no combining marks (Mn, Mc), so scripts that need them cannot be written; none of the four Hangul fillers (U+115F, U+1160,
    /// U+3164, U+FFA0), which are letters that look blank; Normalization Form C only; at most 64 UTF-8 bytes; and the sensitive-input checks.
    /// </summary>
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

    /// <summary>
    /// Validates a bounded list of identifiers or ASCII codes. Rejects null elements, duplicates and too many elements.
    /// The caller's memory is read exactly once, into a private snapshot, and only the snapshot is validated and returned:
    /// validating the caller's span and then copying it would let a thread that owns the array change an element in between.
    /// </summary>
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

        string[] snapshot = values.ToArray();
        for (int i = 0; i < snapshot.Length; i++)
        {
            string? item = snapshot[i];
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
                if (string.Equals(snapshot[j], item, StringComparison.Ordinal))
                {
                    throw new ArgumentException("Duplicate element.", paramName);
                }
            }
        }

        // The snapshot is private and never touched again, so wrapping it without a second copy is safe.
        return ImmutableCollectionsMarshal.AsImmutableArray(snapshot);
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
            // The four Hangul fillers are letters to Unicode (category Lo) but blank in most fonts, so a name that holds one can
            // look empty or shortened in a log.
            bool letterOrDigit = Rune.IsLetterOrDigit(rune) && rune.Value is not (0x115F or 0x1160 or 0x3164 or 0xFFA0);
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

        // Canonically equivalent spellings (U+212B and U+00C5, a Hangul syllable and its jamo) would otherwise give visually
        // identical but distinct scopes. ASCII is always normalised, so skip the check for it.
        if (!Ascii.IsValid(value))
        {
            // In invariant globalization mode the runtime reports every string as normalised, so the check would silently
            // pass. Fail closed there: a non-ASCII identifier cannot be proved NFC, so it is rejected.
            if (!NormalizationIsEnforceable)
            {
                throw new ArgumentException("Non-ASCII identifiers need Unicode normalisation, which this runtime does not provide (invariant globalization mode).", paramName);
            }

            if (!value.IsNormalized(NormalizationForm.FormC))
            {
                throw new ArgumentException("Not in Unicode Normalization Form C.", paramName);
            }
        }

        CheckNotSensitive(value, paramName, checkCredentialMarkers: true);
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

        // Codes come from a controlled vocabulary, and findings such as SEED_PHRASE_REQUESTED are legitimate, so the
        // credential-marker check is not applied to them.
        CheckNotSensitive(value, paramName, checkCredentialMarkers: false);
    }

    private static void CheckNotSensitive(string value, string paramName, bool checkCredentialMarkers)
    {
        // Counts hex digits. One separator between hex digits keeps the run alive and is not counted; two in a row, or any
        // other character, end it.
        int run = 0;
        bool separatorPending = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (char.IsAsciiHexDigit(c))
            {
                run++;
                separatorPending = false;
                if (run >= MinRejectedHexRun)
                {
                    throw new ArgumentException("Looks like an address, hash, key or signature.", paramName);
                }
            }
            else if ((c is '-' or ':' or '.' or '_') && run > 0 && !separatorPending)
            {
                separatorPending = true;
            }
            else
            {
                run = 0;
                separatorPending = false;
            }
        }

        if (!checkCredentialMarkers)
        {
            return;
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
