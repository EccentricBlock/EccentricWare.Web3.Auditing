using EccentricWare.Web3.Auditing.Tests.Writer;

namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>What every diagnostic entry of the package must be, checked on what a logger was handed.</summary>
internal static class DiagnosticAssertions
{
    /// <summary>An event whose every text field is a canary.</summary>
    public static Web3AuditEvent Canary() => LogMirrorAuditWriterTests.CanaryEvent();

    /// <summary>
    /// The entry is a warning under a fixed ID and name, its values are only names, numbers and nulls, it has no exception and no
    /// scope, and nothing in it holds a canary, a fault's message, SQL text or any of <paramref name="forbidden"/> (paths,
    /// connection strings, identifiers).
    /// </summary>
    public static void CarriesNothing(CapturedEntry entry, params string[] forbidden)
    {
        Assert.AreEqual(Microsoft.Extensions.Logging.LogLevel.Warning, entry.Level);
        Assert.IsNotNull(entry.Id.Name);
        Assert.IsNull(entry.Exception, "an exception object carries its message and data into the sink");
        Assert.IsEmpty(entry.Scopes);
        foreach ((string key, object? value) in entry.State)
        {
            Assert.IsTrue(value is null or string or int or long or Enum, $"{entry.Id.Name}.{key} is a {value?.GetType().Name}");
        }

        string everything = entry.Everything();
        foreach (string text in forbidden.Concat(["canary", "918273", "injected", "SELECT", "INSERT", "web3_audit_events", "Data Source", "Password"]))
        {
            Assert.DoesNotContain(text, everything, StringComparison.OrdinalIgnoreCase, entry.Id.Name);
        }
    }
}
