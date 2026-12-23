using System.Collections.Immutable;
using System.Reflection;

namespace EccentricWare.Web3.Auditing.Tests.Events;

/// <summary>
/// Reflection guards for the "add a field" experiment: a new public field of <see cref="Web3AuditEvent"/> must show up in the
/// test helpers and the maximal event, or one of these tests fails. What they cannot reach (the independent encoder, the one-pass
/// size and fingerprint, the random generator and the benchmark events) is listed in docs/agents/change-checklist.md as manual.
/// </summary>
[TestClass]
public sealed class EventFieldCoverageTests
{
    // Public string properties that are deliberately not constructor identifiers. There are none today; an entry needs a reason.
    private static readonly string[] DocumentedStringExclusions = [];

    private static string CamelCase(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static IEnumerable<PropertyInfo> ContentProperties() =>
        typeof(Web3AuditEvent).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => !EventVariants.DerivedProperties.Contains(p.Name));

    [TestMethod]
    public void EveryPublicStringProperty_IsInTheIdentifierFieldLists_OrDocumentedAsExcluded()
    {
        foreach (PropertyInfo property in ContentProperties().Where(p => p.PropertyType == typeof(string)))
        {
            string field = CamelCase(property.Name);
            if (DocumentedStringExclusions.Contains(property.Name))
            {
                continue;
            }

            Assert.Contains(field, EventSpec.AllIdentifierFields, $"Web3AuditEvent.{property.Name} is a string property that is not in EventSpec.AllIdentifierFields, so the per-field rejection tests skip it. Add it to EventSpec (WithField, Required/Optional lists) or to the documented exclusions.");
        }
    }

    [TestMethod]
    public void TheIdentifierFieldLists_AreExactlyTheConstructorsStringParameters()
    {
        ParameterInfo[] parameters = typeof(Web3AuditEvent).GetConstructors().Single().GetParameters();
        string[] required = [.. parameters.Where(p => p.ParameterType == typeof(string) && !p.HasDefaultValue).Select(p => p.Name!)];
        string[] optional = [.. parameters.Where(p => p.ParameterType == typeof(string) && p.HasDefaultValue).Select(p => p.Name!)];

        CollectionAssert.AreEquivalent(required, EventSpec.RequiredIdentifierFields, "EventSpec.RequiredIdentifierFields differs from the required string parameters");
        CollectionAssert.AreEquivalent(optional, EventSpec.OptionalIdentifierFields, "EventSpec.OptionalIdentifierFields differs from the optional string parameters");

        // Every listed field is settable through WithField, so no list entry is a dead name.
        foreach (string field in EventSpec.AllIdentifierFields)
        {
            Assert.AreEqual("x", ReadString(EventSpec.Decision().WithField(field, "x").Build(), field));
        }

        static string ReadString(Web3AuditEvent e, string field) =>
            (string)typeof(Web3AuditEvent).GetProperty(char.ToUpperInvariant(field[0]) + field[1..])!.GetValue(e)!;
    }

    [TestMethod]
    public void EveryContentProperty_IsNonDefaultInAMaximalEvent()
    {
        TestEnv.RequireNonAsciiIdentifiers();
        Web3AuditEvent decision = MaximalEvents.Spec().Build();
        Web3AuditEvent outcome = MaximalEvents.OutcomeSpec().Build();

        foreach (PropertyInfo property in ContentProperties())
        {
            bool covered = IsNonDefault(property.GetValue(decision)) || IsNonDefault(property.GetValue(outcome));
            Assert.IsTrue(covered, $"Web3AuditEvent.{property.Name} is default in MaximalEvents, so the 3,332-byte maximal event and the size limit claims do not cover it. Set it in MaximalEvents.");
        }

        static bool IsNonDefault(object? value) => value switch
        {
            null => false,
            string s => s.Length > 0,
            bool b => b,
            int i => i != 0,
            DateTimeOffset t => t != default,
            ImmutableArray<string> a => a.Length > 0,
            Enum e => Convert.ToInt64(e, System.Globalization.CultureInfo.InvariantCulture) != 0,
            _ => throw new InvalidOperationException($"unhandled property type {value.GetType()}: teach IsNonDefault about it"),
        };
    }
}
