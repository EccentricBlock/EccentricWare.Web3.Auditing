namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

internal static class TestEnv
{
    /// <summary>
    /// False under invariant globalization mode (DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1), where the runtime reports every string as
    /// normalised. The library then fails closed and rejects every non-ASCII identifier.
    /// </summary>
    public static bool RuntimeCanNormalise { get; } = !"\u212B".IsNormalized(System.Text.NormalizationForm.FormC);

    /// <summary>Skips the calling test when it needs a non-ASCII identifier that the runtime mode cannot admit.</summary>
    public static void RequireNonAsciiIdentifiers()
    {
        if (!RuntimeCanNormalise)
        {
            Assert.Inconclusive("Invariant globalization mode: the library fails closed on non-ASCII identifiers, so a test that builds one is skipped. NonAsciiIdentifiers_AreNeverAcceptedUnlessNfcCanBeEnforced covers this mode.");
        }
    }
}
