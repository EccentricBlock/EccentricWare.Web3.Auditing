using System.Text;

namespace EccentricWare.Web3.Auditing.Tests.Events;

[TestClass]
public sealed class Web3AuditEventValidationTests
{
    // Each of these must be rejected wherever an identifier is accepted.
    public static IEnumerable<string> RejectedIdentifiers { get; } =
    [
        "",
        " ",
        "a b",
        " leading",
        "trailing ",
        "a\nb",
        "a\rb",
        "a\tb",
        "a\0b",
        "a\u007Fb",
        "a\u0085b",
        "a\u2028b",
        "a\u200Bb",
        "a\u202Eb",
        "\u202Eab",
        "-lead",
        "_lead",
        ".lead",
        ":lead",
        "a/b",
        "https://example.test/x",
        "a?b",
        "a=b",
        "a&b",
        "a\"b",
        "a\\b",
        "a,b",
        "a;b",
        "{\"a\":1}",
        "a<b>",
        "e\u0301",
        "smile\U0001F600",
        "\uD800",
        "a\uDC00",
        "a\uD800b",
        "\uDC00\uD800",
    ];

    [TestMethod]
    public void RequiredIdentifierFields_Null_ThrowArgumentNullWithTheParameterName()
    {
        foreach (string field in EventSpec.RequiredIdentifierFields)
        {
            ArgumentNullException ex = Assert.ThrowsExactly<ArgumentNullException>(
                () => EventSpec.Decision().WithField(field, null).Build(), field);
            Assert.AreEqual(field, ex.ParamName);
        }
    }

    [TestMethod]
    public void OptionalIdentifierFields_Null_AreAbsent()
    {
        foreach (string field in EventSpec.OptionalIdentifierFields)
        {
            Web3AuditEvent e = EventSpec.Decision().WithField(field, null).Build();
            Assert.IsNotNull(e, field);
        }
    }

    [TestMethod]
    public void EveryIdentifierField_RejectsEveryDisallowedValue_AndNamesTheField()
    {
        foreach (string field in EventSpec.AllIdentifierFields)
        {
            foreach (string value in RejectedIdentifiers)
            {
                ArgumentException ex = Assert.Throws<ArgumentException>(
                    () => EventSpec.Decision().WithField(field, value).Build(),
                    $"{field} accepted {Describe(value)}");
                Assert.AreEqual(field, ex.ParamName, $"{field} / {Describe(value)}");
            }
        }
    }

    [TestMethod]
    public void EveryControlCharacter_IsRejectedInsideAnIdentifier()
    {
        for (int c = 0; c < 0x20; c++)
        {
            AssertRejected("ab" + (char)c + "cd");
        }

        for (int c = 0x7F; c <= 0x9F; c++)
        {
            AssertRejected("ab" + (char)c + "cd");
        }

        static void AssertRejected(string value) =>
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("scope", value).Build(), Describe(value));
    }

    [TestMethod]
    public void EveryControlCharacter_IsRejectedInsideACode()
    {
        for (int c = 0; c < 0x20; c++)
        {
            string code = "AB" + (char)c + "CD";
            Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = [code] }).Build(), Describe(code));
        }

        string del = "AB\u007FCD";
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { GapCodes = [del] }).Build());
    }

    [TestMethod]
    [DataRow("a-b_c.d:e")]
    [DataRow("A1")]
    [DataRow("0abc")]
    [DataRow("caf\u00E9")]
    [DataRow("\u65E5\u672C\u8A9E")]
    [DataRow("\u0645\u0631\u062D\u0628\u0627")]
    [DataRow("\U0001D49C-script")]
    public void Identifiers_AcceptNfcLettersAndDigitsAndTheFourJoiners(string value)
    {
        TestEnv.RequireNonAsciiIdentifiers();
        Web3AuditEvent e = EventSpec.Decision().WithField("scope", value).Build();

        Assert.AreEqual(value, e.Scope);
    }

    [TestMethod]
    [DataRow("password-1")]
    [DataRow("MyPassWord")]
    [DataRow("passwd")]
    [DataRow("x-secret-y")]
    [DataRow("api_key")]
    [DataRow("API-KEY")]
    [DataRow("apikey")]
    [DataRow("Bearer")]
    [DataRow("authorization")]
    [DataRow("mnemonic1")]
    [DataRow("private-key")]
    [DataRow("privateKey")]
    [DataRow("seed_phrase")]
    [DataRow("seedphrase")]
    [DataRow("seed-phrase")]
    [DataRow("private_key")]
    public void CredentialMarkers_AreRejectedInIdentifiersAndReferences_ButNotInCodes(string value)
    {
        foreach (string field in EventSpec.AllIdentifierFields)
        {
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField(field, value).Build(), field);
        }

        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = [value] }).Build());

        // Codes come from a controlled vocabulary and findings about secrets are legitimate, so markers are not checked.
        Web3AuditEvent withCodes = (EventSpec.Decision() with { FindingCodes = [value], GapCodes = [value] }).Build();
        Assert.AreEqual(value, withCodes.FindingCodes[0]);
        Assert.AreEqual(value, withCodes.GapCodes[0]);
    }

    [TestMethod]
    [DataRow("SEED_PHRASE_REQUESTED")]
    [DataRow("PRIVATE_KEY_REQUEST")]
    [DataRow("EIP7702_AUTHORIZATION_PRESENT")]
    [DataRow("BEARER_TOKEN_IN_PARAMS")]
    [DataRow("SECRET_IN_CALLDATA")]
    [DataRow("PASSWORD_PROMPT_DETECTED")]
    public void PlausibleSecurityFindings_AreAcceptedAsCodes(string code)
    {
        Web3AuditEvent e = (EventSpec.Verification() with { FindingCodes = [code] }).Build();

        Assert.AreEqual(code, e.FindingCodes[0]);
    }

    [TestMethod]
    public void HexRuns_OfFortyDigitsOrMore_AreRejected_AndThirtyNineAreAccepted()
    {
        string run39 = new('a', 39);
        string run40 = new('a', 40);

        Assert.AreEqual(run39, EventSpec.Decision().WithField("scope", run39).Build().Scope);
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("scope", run40).Build());

        string address = "0x" + new string('A', 40);
        string privateKey = "0x" + new string('7', 64);
        string signature = "0x" + new string('c', 130);
        foreach (string value in new[] { address, privateKey, signature })
        {
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("requestReference", value).Build());
            Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = [value] }).Build());
        }

        // A GUID has 32 digits, below the threshold, in either form.
        string guid = Guid.NewGuid().ToString("D");
        Assert.AreEqual(guid, EventSpec.Decision().WithField("eventId", guid).Build().EventId);
        string compactGuid = Guid.NewGuid().ToString("N");
        Assert.AreEqual(compactGuid, EventSpec.Decision().WithField("eventId", compactGuid).Build().EventId);
    }

    [TestMethod]
    public void HexRuns_AreStillRejectedInCodes()
    {
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = ["A" + new string('b', 41)] }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { GapCodes = [new string('1', 40)] }).Build());
    }

    [TestMethod]
    public void HexRuns_ASingleSeparatorBetweenDigitsDoesNotBreakTheRun()
    {
        string hex39 = new('a', 39);
        string hex24 = new('b', 24);

        // 39 digits, one dash, 24 more: 63 digits in a run. The old check reset at the dash and accepted it.
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("requestReference", hex39 + "-" + hex24).Build());
        foreach (char separator in new[] { '-', ':', '.', '_' })
        {
            string split = new string('c', 20) + separator + new string('c', 20);
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("requestReference", split).Build(), $"40 digits split by '{separator}'");
            Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = [split] }).Build(), $"code, 40 digits split by '{separator}'");
        }

        // A 64-digit key split in halves.
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("factsReference", new string('7', 32) + "-" + new string('7', 32)).Build());
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("factsReference", new string('7', 20) + "-" + new string('7', 20) + "-" + new string('7', 24)).Build());

        // Separators are not counted as digits: 39 digits in total stay below the threshold however they are split.
        Assert.AreEqual(new string('a', 20) + "-" + new string('a', 19), EventSpec.Decision().WithField("requestReference", new string('a', 20) + "-" + new string('a', 19)).Build().RequestReference);

        // Two separators in a row, or any other character, end the run.
        Assert.IsNotNull(EventSpec.Decision().WithField("requestReference", new string('a', 30) + "--" + new string('a', 30)).Build());
        Assert.IsNotNull(EventSpec.Decision().WithField("requestReference", new string('a', 30) + "z" + new string('a', 30)).Build());
        Assert.IsNotNull(EventSpec.Decision().WithField("requestReference", new string('a', 30) + "-z-" + new string('a', 30)).Build());
    }

    [TestMethod]
    public void FalsePositiveCorpus_OfOrdinaryIdentifiers_IsAccepted()
    {
        string[] ordinary =
        [
            "tenant-a",
            "evt-00000042",
            "2026-12-23",
            "2026-12-23T10:30:15.123Z".Replace("T", "t", StringComparison.Ordinal),
            "1.2.3",
            "v1.2.3-rc.1",
            Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301").ToString("D"),
            Guid.Parse("3f2504e0-4f89-11d3-9a0c-0305e82c3301").ToString("N"),
            "chaindall.host",
            "op-0001",
            "req:9f2c",
            "policy:pilot-1",
            "sha256:" + new string('a', 32),
            "memory:" + Guid.Empty.ToString("N"),
        ];

        foreach (string value in ordinary)
        {
            foreach (string field in EventSpec.AllIdentifierFields)
            {
                Assert.AreEqual(value, ReadField(EventSpec.Decision().WithField(field, value).Build(), field), $"{field} rejected {value}");
            }
        }

        static string ReadField(Web3AuditEvent e, string field) => field switch
        {
            "scope" => e.Scope,
            "producer" => e.Producer,
            "eventId" => e.EventId,
            "operationId" => e.OperationId,
            "attemptId" => e.AttemptId,
            "parentEventId" => e.ParentEventId!,
            "requestReference" => e.RequestReference!,
            "expectationReference" => e.ExpectationReference!,
            "policyReference" => e.PolicyReference!,
            "factsReference" => e.FactsReference!,
            "engineReference" => e.EngineReference!,
            _ => e.PackReference!,
        };
    }

    [TestMethod]
    public void TheShaPrefixCountsFourHexDigits_SoTruncatedHashesTakeAtMost35Digits()
    {
        // "sha256" contains the hex digits a, 2, 5 and 6, and a single ':' does not break a run, so the prefix counts four.
        string at35 = "sha256:" + new string('f', 35);
        string at36 = "sha256:" + new string('f', 36);

        Assert.AreEqual(at35, EventSpec.Decision().WithField("requestReference", at35).Build().RequestReference);
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("requestReference", at36).Build());
    }

    [TestMethod]
    public void TheBackstopIsAHeuristic_BareHostNamesPassAndHarmlessWordsContainingMarkersDoNot()
    {
        // Documented limits, asserted so they stay documented. A URL cannot be stored, but a bare host name and a scheme without a
        // slash are only letters, digits, '.' and ':', so they pass. Harmless words that contain a marker are false positives.
        foreach (string passes in new[] { "example.test", "https:example.test", "p4ssw0rd", "s3cret", "bearer1".Replace("bearer", "bear3r", StringComparison.Ordinal) })
        {
            Assert.AreEqual(passes, EventSpec.Decision().WithField("requestReference", passes).Build().RequestReference, passes);
        }

        foreach (string falsePositive in new[] { "secretary", "passwordless", "authorization-v2" })
        {
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("scope", falsePositive).Build(), falsePositive);
        }
    }

    [TestMethod]
    public void AGitSha1AndA40DigitDecimalRun_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("requestReference", "da39a3ee5e6b4b0d3255bfef95601890afd80709").Build());
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("requestReference", new string('9', 40)).Build());
    }

    // Unicode normalisation: identifiers must be in Normalization Form C.
    [TestMethod]
    [DataRow("\u212B", "angstrom sign, canonically equivalent to U+00C5")]
    [DataRow("\u212A", "kelvin sign, canonically equivalent to K")]
    [DataRow("a\u212Bb", "angstrom sign inside a word")]
    [DataRow("\u1112\u1161\u11AB", "Hangul conjoining jamo that compose to one syllable")]
    [DataRow("e\u0301", "e with a combining acute (NFD)")]
    [DataRow("\u2126", "ohm sign, canonically equivalent to omega")]
    public void NonNfcIdentifiers_AreRejected(string value, string why)
    {
        foreach (string field in EventSpec.AllIdentifierFields)
        {
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField(field, value).Build(), $"{field}: {why}");
        }

        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = [value] }).Build());
    }

    [TestMethod]
    public void NonAsciiIdentifiers_AreNeverAcceptedUnlessNfcCanBeEnforced()
    {
        // In normal mode the runtime can normalise, so U+212B is rejected and a precomposed letter is accepted. In invariant
        // globalization mode (DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1) the runtime reports everything as normalised, and the
        // library fails closed: every non-ASCII identifier is rejected instead of letting a non-NFC one through.
        bool runtimeCanNormalise = !"\u212B".IsNormalized(System.Text.NormalizationForm.FormC);

        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("scope", "\u212B").Build());
        if (runtimeCanNormalise)
        {
            Assert.AreEqual("\u00E9", EventSpec.Decision().WithField("scope", "\u00E9").Build().Scope);
        }
        else
        {
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("scope", "\u00E9").Build());
        }
    }

    [TestMethod]
    public void TheNonNfcSamples_AreReallyNonNormalisedAndTheirNfcFormsAreAccepted()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        // Guards the data above: each rejected sample normalises to something different, and that form is accepted.
        foreach (string value in new[] { "\u212B", "\u212A", "\u1112\u1161\u11AB", "\u2126" })
        {
            string nfc = value.Normalize(System.Text.NormalizationForm.FormC);
            Assert.AreNotEqual(value, nfc);
            Assert.AreEqual(nfc, EventSpec.Decision().WithField("scope", nfc).Build().Scope);
        }
    }

    [TestMethod]
    [DataRow("\u00C5")]
    [DataRow("\u00E9")]
    [DataRow("\uD55C\uAD6D")]
    [DataRow("\u65E5\u672C\u8A9E")]
    [DataRow("\u041C\u043E\u0441\u043A\u0432\u0430")]
    [DataRow("\u05E9\u05DC\u05D5\u05DD")]
    [DataRow("\u0391\u03B8\u03AE\u03BD\u03B1")]
    public void NfcIdentifiers_OfSeveralScripts_AreAccepted(string value)
    {
        TestEnv.RequireNonAsciiIdentifiers();
        Assert.IsTrue(value.IsNormalized(System.Text.NormalizationForm.FormC));
        Assert.AreEqual(value, EventSpec.Decision().WithField("scope", value).Build().Scope);
    }

    [TestMethod]
    public void ScriptsThatNeedCombiningMarks_CannotBeWritten()
    {
        // The rule is letters (L*) and decimal digits (Nd) only. These Devanagari and Thai words need Mn or Mc marks.
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("scope", "\u0928\u092E\u0938\u094D\u0924\u0947").Build());
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("scope", "\u0E2A\u0E27\u0E31\u0E2A\u0E14\u0E35").Build());
    }

    [TestMethod]
    public void LookalikesAcrossScripts_AreNotDetected_SoTheyAreDistinctScopes()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        Web3AuditEvent latin = EventSpec.Decision().WithField("scope", "scope-a").Build();
        Web3AuditEvent cyrillicA = EventSpec.Decision().WithField("scope", "scope-\u0430").Build(); // U+0430 looks like Latin a

        Assert.AreNotEqual(latin.Scope, cyrillicA.Scope);
        Assert.AreNotEqual(latin, cyrillicA);
    }

    [TestMethod]
    public void RejectedValues_NeverAppearInTheExceptionMessage_OnAnyRejectionPath()
    {
        // One value per rejection path: allowlist, control character, length, hex run, credential marker.
        string[] values =
        [
            "alpha beta HUNTER2 gamma",                     // outside the allowlist (spaces)
            "ab\u0007HUNTER2",                              // control character
            "HUNTER2" + new string('z', 70),                 // too long
            "HUNTER2" + new string('c', 45),                 // hex run
            "my-password-HUNTER2",                           // credential marker
            "http://HUNTER2.example/path",                   // URL-like
        ];

        foreach (string value in values)
        {
            foreach (string field in EventSpec.AllIdentifierFields)
            {
                AssertNoEcho(Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField(field, value).Build()), value, field);
            }

            AssertNoEcho(Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = [value] }).Build()), value, "evidence");
            if (!value.Contains("password", StringComparison.Ordinal))
            {
                // Credential markers are not checked in codes, so the marker value is a valid code.
                AssertNoEcho(Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = [value] }).Build()), value, "finding code");
                AssertNoEcho(Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { GapCodes = [value] }).Build()), value, "gap code");
            }

            AssertNoEcho(Assert.Throws<ArgumentException>(() => new AuditReceipt(AuditReceiptStatus.Failed, AuditReceiptReason.None, value, TestEvents.Decision("evt-1"))), value, "receipt writer");
            AssertNoEcho(Assert.Throws<ArgumentException>(() => TestEvents.Writer(writerId: value)), value, "writer id");
        }

        static void AssertNoEcho(ArgumentException ex, string value, string where)
        {
            Assert.DoesNotContain("HUNTER2", ex.Message, $"{where}: message echoed the value");
            Assert.DoesNotContain(value, ex.Message, $"{where}: message echoed the value");
        }
    }

    [TestMethod]
    public void ContentHashReferences_InTheDocumentedWorkaroundForms_AreAccepted_AndAFullHexDigestIsNot()
    {
        byte[] digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("request-body-17"));
        string fullHex = Convert.ToHexStringLower(digest); // 64 digits
        string truncated = "sha256:" + fullHex[..32];      // under 40 hex digits
        string base64Url = "sha256:" + Convert.ToBase64String(digest).TrimEnd('=').Replace('+', '-').Replace('/', '_'); // 43 characters
        string base32 = "sha256:" + Base32(digest);        // 52 characters
        string scopedRevision = "facts:rev-12";

        Assert.AreEqual(39, truncated.Length); // guards the test: prefix plus 32 digits
        foreach (string accepted in new[] { truncated, base64Url, base32, scopedRevision, fullHex[..39] })
        {
            foreach (string field in EventSpec.ReferenceFields)
            {
                Assert.AreEqual(accepted, ReadBack(EventSpec.Decision().WithField(field, accepted).Build(), field), $"{field} rejected {accepted}");
            }

            Web3AuditEvent withEvidence = (EventSpec.Decision() with { EvidenceReferences = [accepted] }).Build();
            Assert.AreEqual(accepted, withEvidence.EvidenceReferences[0]);
        }

        foreach (string rejected in new[] { fullHex, "0x" + fullHex, "sha256:" + fullHex })
        {
            foreach (string field in EventSpec.ReferenceFields)
            {
                Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField(field, rejected).Build(), $"{field} accepted {rejected}");
            }

            Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = [rejected] }).Build());
        }

        // A bare base64url value can start with '-' or '_', which an identifier may not. The documented form carries a prefix.
        Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField("requestReference", "-" + base64Url[7..]).Build());

        static string ReadBack(Web3AuditEvent e, string field) => field switch
        {
            "requestReference" => e.RequestReference!,
            "expectationReference" => e.ExpectationReference!,
            "policyReference" => e.PolicyReference!,
            "factsReference" => e.FactsReference!,
            "engineReference" => e.EngineReference!,
            _ => e.PackReference!,
        };

        static string Base32(byte[] bytes)
        {
            const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
            StringBuilder sb = new();
            int buffer = 0;
            int bits = 0;
            foreach (byte b in bytes)
            {
                buffer = (buffer << 8) | b;
                bits += 8;
                while (bits >= 5)
                {
                    sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                    bits -= 5;
                }
            }

            if (bits > 0)
            {
                sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
            }

            return sb.ToString();
        }
    }

    // Identifier byte limit: 64 UTF-8 bytes, not 64 characters.
    [TestMethod]
    public void Identifier_ExactByteBoundary_AsciiIsAcceptedAt64AndRejectedAt65()
    {
        Assert.AreEqual(64, Utf8Bytes(Build(new string('z', 64))));
        Assert.Throws<ArgumentException>(() => Build(new string('z', 65)));
    }

    [TestMethod]
    public void Identifier_ExactByteBoundary_TwoByteCharacters()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        string ok = new('\u00E9', 32);
        string tooLong = new('\u00E9', 33);

        Assert.AreEqual(64, Utf8Bytes(ok));
        Assert.AreEqual(ok, Build(ok));
        Assert.AreEqual(33, tooLong.Length); // fewer than 64 characters, but 66 bytes
        Assert.AreEqual(66, Utf8Bytes(tooLong));
        Assert.Throws<ArgumentException>(() => Build(tooLong));
    }

    [TestMethod]
    public void Identifier_ExactByteBoundary_ThreeByteCharacters()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        string ok = new('\u65E5', 21); // 63 bytes
        string ok64 = ok + "a"; // 64 bytes
        string tooLong = new('\u65E5', 22); // 66 bytes

        Assert.AreEqual(63, Utf8Bytes(ok));
        Assert.AreEqual(ok, Build(ok));
        Assert.AreEqual(64, Utf8Bytes(ok64));
        Assert.AreEqual(ok64, Build(ok64));
        Assert.Throws<ArgumentException>(() => Build(tooLong));
        Assert.Throws<ArgumentException>(() => Build(ok64 + "a"));
    }

    [TestMethod]
    public void Identifier_ExactByteBoundary_FourByteCharacters()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        string ok = string.Concat(Enumerable.Repeat("\U0001D49C", 16)); // 32 UTF-16 units, 64 bytes
        string tooLong = ok + "\U0001D49C"; // 68 bytes, 34 UTF-16 units

        Assert.AreEqual(32, ok.Length);
        Assert.AreEqual(64, Utf8Bytes(ok));
        Assert.AreEqual(ok, Build(ok));
        Assert.AreEqual(68, Utf8Bytes(tooLong));
        Assert.Throws<ArgumentException>(() => Build(tooLong));
    }

    [TestMethod]
    public void Identifier_ExactByteBoundary_MixedWidthsStraddlingTheLimit()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        string sixtyTwoPlusTwo = new string('z', 62) + "\u00E9"; // 64 bytes
        string sixtyThreePlusTwo = new string('z', 63) + "\u00E9"; // 65 bytes, 64 characters
        string sixtyOnePlusThree = new string('z', 61) + "\u65E5"; // 64 bytes
        string sixtyTwoPlusThree = new string('z', 62) + "\u65E5"; // 65 bytes
        string sixtyPlusFour = new string('z', 60) + "\U0001D49C"; // 64 bytes
        string sixtyOnePlusFour = new string('z', 61) + "\U0001D49C"; // 65 bytes

        Assert.AreEqual(sixtyTwoPlusTwo, Build(sixtyTwoPlusTwo));
        Assert.AreEqual(64, sixtyThreePlusTwo.Length);
        Assert.Throws<ArgumentException>(() => Build(sixtyThreePlusTwo));
        Assert.AreEqual(sixtyOnePlusThree, Build(sixtyOnePlusThree));
        Assert.Throws<ArgumentException>(() => Build(sixtyTwoPlusThree));
        Assert.AreEqual(sixtyPlusFour, Build(sixtyPlusFour));
        Assert.Throws<ArgumentException>(() => Build(sixtyOnePlusFour));
    }

    [TestMethod]
    public void EveryIdentifierField_AppliesTheSameByteLimit()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        string ok = new('\u00E9', 32);
        string tooLong = new('\u00E9', 33);
        foreach (string field in EventSpec.AllIdentifierFields)
        {
            Assert.IsNotNull(EventSpec.Decision().WithField(field, ok).Build(), field);
            Assert.Throws<ArgumentException>(() => EventSpec.Decision().WithField(field, tooLong).Build(), field);
        }

        Assert.IsNotNull((EventSpec.Decision() with { EvidenceReferences = [ok] }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = [tooLong] }).Build());
    }

    // Codes: ASCII only, 48 characters.
    [TestMethod]
    [DataRow("TX-01")]
    [DataRow("approved")]
    [DataRow("knownToken")]
    [DataRow("A.b:c_d-e")]
    [DataRow("0")]
    public void Codes_AcceptShortAscii(string code)
    {
        Web3AuditEvent e = (EventSpec.Decision() with { FindingCodes = [code], GapCodes = [code] }).Build();

        Assert.AreEqual(code, e.FindingCodes[0]);
        Assert.AreEqual(code, e.GapCodes[0]);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("a b")]
    [DataRow("-A")]
    [DataRow("_A")]
    [DataRow("C\u00D3DIGO")]
    [DataRow("\u65E5\u672C")]
    [DataRow("\u0661\u0662")] // Arabic-Indic digits
    [DataRow("\uFF21\uFF22")] // fullwidth letters
    [DataRow("A/B")]
    [DataRow("A=B")]
    [DataRow("e\u0301")]
    public void Codes_RejectNonAllowlistedCharacters(string code)
    {
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = [code] }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { GapCodes = [code] }).Build());
    }

    [TestMethod]
    public void Codes_ExactLengthBoundary()
    {
        string ok = new('Z', Web3AuditEvent.MaxCodeLength);
        string tooLong = new('Z', Web3AuditEvent.MaxCodeLength + 1);

        Assert.AreEqual(48, Web3AuditEvent.MaxCodeLength);
        Assert.AreEqual(ok, (EventSpec.Decision() with { FindingCodes = [ok] }).Build().FindingCodes[0]);
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = [tooLong] }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { GapCodes = [tooLong] }).Build());
    }

    [TestMethod]
    public void Lists_ExactCountBoundaries()
    {
        string[] codes16 = Enumerable.Range(0, 16).Select(i => "C" + i).ToArray();
        string[] codes17 = Enumerable.Range(0, 17).Select(i => "C" + i).ToArray();
        string[] refs8 = Enumerable.Range(0, 8).Select(i => "ref:" + i).ToArray();
        string[] refs9 = Enumerable.Range(0, 9).Select(i => "ref:" + i).ToArray();

        Assert.HasCount(16, (EventSpec.Decision() with { FindingCodes = codes16 }).Build().FindingCodes);
        Assert.HasCount(16, (EventSpec.Decision() with { GapCodes = codes16 }).Build().GapCodes);
        Assert.HasCount(8, (EventSpec.Decision() with { EvidenceReferences = refs8 }).Build().EvidenceReferences);
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = codes17 }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { GapCodes = codes17 }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = refs9 }).Build());
    }

    [TestMethod]
    public void Lists_RejectDuplicatesAndNullElements_SoNothingIsDroppedSilently()
    {
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = ["TX-01", "TX-01"] }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { GapCodes = ["G1", "G1"] }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = ["r:1", "r:1"] }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { FindingCodes = new string[] { "A", null! } }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { EvidenceReferences = new string[] { null! } }).Build());
    }

    [TestMethod]
    public void Lists_KeepEntriesThatDifferOnlyInCase_BecauseEntriesAreComparedOrdinally()
    {
        string[] codes = ["tx-01", "TX-01"];
        string[] references = ["ref:a", "REF:A"];

        Web3AuditEvent e = (EventSpec.Decision() with { FindingCodes = codes, GapCodes = codes, EvidenceReferences = references }).Build();

        CollectionAssert.AreEqual(codes, e.FindingCodes.ToArray());
        CollectionAssert.AreEqual(codes, e.GapCodes.ToArray());
        CollectionAssert.AreEqual(references, e.EvidenceReferences.ToArray());
    }

    [TestMethod]
    public void UnknownCodes_AreKeptVerbatimAndInOrder()
    {
        string[] codes = ["NEW_CODE_FROM_A_FUTURE_PACK", "AA", "TX-01"];

        Web3AuditEvent e = (EventSpec.Decision() with { FindingCodes = codes }).Build();

        CollectionAssert.AreEqual(codes, e.FindingCodes.ToArray());
    }

    [TestMethod]
    public void UndefinedOrUnsetEnums_AreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { Kind = Web3AuditEventKind.None }).Build());
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { Kind = (Web3AuditEventKind)99 }).Build());
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { Disposition = (AuditDisposition)99 }).Build());
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { Comparison = (AuditComparison)(-1) }).Build());
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { ExpectationLink = (AuditExpectationLink)99 }).Build());
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Outcome() with { ObservedOutcome = (AuditObservedOutcome)99 }).Build());
    }

    [TestMethod]
    public void NegativeItemOrdinal_IsRejected_AndZeroAndMaxAreAccepted()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { ItemOrdinal = -1 }).Build());
        Assert.AreEqual(0, (EventSpec.Decision() with { ItemOrdinal = 0 }).Build().ItemOrdinal);
        Assert.AreEqual(int.MaxValue, (EventSpec.Decision() with { ItemOrdinal = int.MaxValue }).Build().ItemOrdinal);
    }

    [TestMethod]
    public void ARejectedItemOrdinal_IsNotEchoed_InTheMessageOrTheActualValue()
    {
        ArgumentOutOfRangeException ex = Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { ItemOrdinal = -1234567890 }).Build());

        Assert.AreEqual("itemOrdinal", ex.ParamName);
        Assert.DoesNotContain("1234567890", ex.Message);
        Assert.IsNull(ex.ActualValue);
    }

    [TestMethod]
    public void Time_DefaultOrBeforeTheEpoch_IsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { ObservedAt = default }).Build());
        Assert.Throws<ArgumentOutOfRangeException>(() => (EventSpec.Decision() with { ObservedAt = DateTimeOffset.UnixEpoch.AddMilliseconds(-1) }).Build());
    }

    // Kind rules.
    [TestMethod]
    public void Verification_RejectsDecisionDispositionsOutcomesAndWithholding()
    {
        foreach (AuditDisposition d in new[] { AuditDisposition.Allow, AuditDisposition.Deny, AuditDisposition.Review, AuditDisposition.Unknown })
        {
            Assert.Throws<ArgumentException>(() => (EventSpec.Verification() with { Disposition = d }).Build(), d.ToString());
        }

        Assert.Throws<ArgumentException>(() => (EventSpec.Verification() with { ObservedOutcome = AuditObservedOutcome.Failed }).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Verification() with { ActionWithheld = true }).Build());
    }

    [TestMethod]
    public void Decision_RequiresADispositionAndRejectsAnObservedOutcome()
    {
        ArgumentException none = Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { Disposition = AuditDisposition.None }).Build());
        Assert.AreEqual("disposition", none.ParamName);
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { ObservedOutcome = AuditObservedOutcome.Succeeded }).Build());
    }

    [TestMethod]
    public void Outcome_RequiresAParentAndAnObservedOutcome()
    {
        ArgumentException noParent = Assert.Throws<ArgumentException>(() => (EventSpec.Outcome() with { ParentEventId = null }).Build());
        Assert.AreEqual("parentEventId", noParent.ParamName);
        ArgumentException noOutcome = Assert.Throws<ArgumentException>(() => (EventSpec.Outcome() with { ObservedOutcome = AuditObservedOutcome.None }).Build());
        Assert.AreEqual("observedOutcome", noOutcome.ParamName);
    }

    [TestMethod]
    public void Outcome_RejectsDecisionResultsAndDecisionInputs()
    {
        EventSpec o = EventSpec.Outcome();

        Assert.Throws<ArgumentException>(() => (o with { Disposition = AuditDisposition.Allow }).Build());
        Assert.Throws<ArgumentException>(() => (o with { Comparison = AuditComparison.Match }).Build());
        Assert.Throws<ArgumentException>(() => (o with { ExpectationLink = AuditExpectationLink.Linked }).Build());
        Assert.Throws<ArgumentException>(() => (o with { ExpectationReference = "order:1" }).Build());
        Assert.Throws<ArgumentException>(() => (o with { PolicyReference = "policy:1" }).Build());
        Assert.Throws<ArgumentException>(() => (o with { FactsReference = "facts:1" }).Build());
        Assert.Throws<ArgumentException>(() => (o with { EngineReference = "engine:1" }).Build());
        Assert.Throws<ArgumentException>(() => (o with { PackReference = "pack:1" }).Build());
        Assert.Throws<ArgumentException>(() => (o with { ActionWithheld = true }).Build());
    }

    [TestMethod]
    public void AnEvent_CannotBeItsOwnParent()
    {
        Assert.Throws<ArgumentException>(() => (EventSpec.Outcome("evt-outcome-1")).Build());
        Assert.Throws<ArgumentException>(() => (EventSpec.Decision() with { ParentEventId = "evt-0001" }).Build());
    }

    // Letters to Unicode (category Lo) that are blank in most fonts, so a name that holds one can look empty or shortened in a log.
    [TestMethod]
    [DataRow(0x115F)]
    [DataRow(0x1160)]
    [DataRow(0x3164)]
    [DataRow(0xFFA0)]
    public void AHangulFiller_IsRejected_InEveryIdentifierFieldAndEvidenceReference_WithoutEchoingTheValue(int codePoint)
    {
        string filler = char.ConvertFromUtf32(codePoint);
        foreach (string value in new[] { filler, filler + "zq7x", "zq" + filler + "7x", "zq7x" + filler })
        {
            foreach (string field in EventSpec.AllIdentifierFields)
            {
                AssertRefused(field, () => EventSpec.Decision().WithField(field, value).Build());
            }

            AssertRefused("evidenceReferences", () => (EventSpec.Decision() with { EvidenceReferences = ["capture-1", value] }).Build());
        }

        void AssertRefused(string paramName, Action build)
        {
            ArgumentException refused = Assert.ThrowsExactly<ArgumentException>(build, paramName);
            Assert.AreEqual(paramName, refused.ParamName);
            Assert.StartsWith("Contains a character outside the allowlist.", refused.Message);
            Assert.IsFalse(refused.Message.Contains(filler, StringComparison.Ordinal) || refused.Message.Contains("zq", StringComparison.Ordinal), refused.Message);
        }
    }

    // The guard names four code points and no range: their neighbours are visible letters and stay accepted.
    [TestMethod]
    [DataRow(0x115E)]
    [DataRow(0x1161)]
    [DataRow(0x3163)]
    [DataRow(0x3165)]
    [DataRow(0xFFA1)]
    public void ALetterBesideAHangulFiller_IsStillAccepted(int codePoint)
    {
        TestEnv.RequireNonAsciiIdentifiers();
        string value = "a" + char.ConvertFromUtf32(codePoint);

        Assert.AreEqual(value, Build(value));
    }

    private static string Build(string scope) => EventSpec.Decision().WithField("scope", scope).Build().Scope;

    private static int Utf8Bytes(string s) => Encoding.UTF8.GetByteCount(s);

    private static string Describe(string value)
    {
        StringBuilder sb = new();
        foreach (char c in value)
        {
            sb.Append(char.IsAsciiLetterOrDigit(c) ? c.ToString() : $"\\u{(int)c:X4}");
        }

        return sb.ToString();
    }
}
