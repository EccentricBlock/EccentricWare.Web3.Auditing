using System.Reflection;
using Microsoft.Extensions.Logging;

namespace EccentricWare.Web3.Auditing.Tests;

/// <summary>
/// The log event IDs and names are a contract with whoever queries a host's log. Every <c>LoggerMessage</c> method of the assembly
/// has its own ID inside the range of its source, an explicit name, and a constant level.
/// </summary>
[TestClass]
public sealed class LoggingContractTests
{
    // The ranges, never reused: the mirror 1000 to 1099, writers 2000 to 2999, the reader 3000 to 3999, the schema 4000 to 4999.
    private static readonly Dictionary<string, (int First, int Last)> Ranges = new(StringComparer.Ordinal)
    {
        ["LogMirrorAuditWriter"] = (1000, 1099),
        ["JsonlWriterLog"] = (2000, 2099),
        ["EfWriterLog"] = (2100, 2199),
        ["EfReaderLog"] = (3000, 3999),
    };

    internal static IReadOnlyList<(Type Source, MethodInfo Method, LoggerMessageAttribute Message)> Messages() =>
    [
        .. from type in typeof(Web3AuditEvent).Assembly.GetTypes()
           from method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
           let message = method.GetCustomAttribute<LoggerMessageAttribute>()
           where message is not null
           select (type.DeclaringType ?? type, method, message),
    ];

    [TestMethod]
    [Timeout(60_000)]
    public void EveryLogMessage_HasItsOwnId_AnExplicitName_AFixedLevel_AndAnIdInTheRangeOfItsSource()
    {
        IReadOnlyList<(Type Source, MethodInfo Method, LoggerMessageAttribute Message)> messages = Messages();

        Assert.IsNotEmpty(messages, "the attributes are read from the built assembly");
        Assert.HasCount(messages.Count, messages.Select(m => m.Message.EventId).Distinct().ToArray(), "an event ID is used once");
        Assert.HasCount(messages.Count, messages.Select(m => m.Message.EventName).Distinct().ToArray(), "an event name is used once");
        foreach ((Type source, MethodInfo method, LoggerMessageAttribute message) in messages)
        {
            string what = $"{source.Name}.{method.Name}";
            Assert.IsFalse(string.IsNullOrEmpty(message.EventName), what + " names its event, so renaming the method changes nothing");
            Assert.AreNotEqual(LogLevel.None, message.Level, what + " has a level of its own");
            Assert.IsTrue(Ranges.TryGetValue(source.Name.Split('`')[0], out (int First, int Last) range), what + " is in no known range");
            Assert.IsTrue(message.EventId >= range.First && message.EventId <= range.Last, $"{what}: {message.EventId} is outside {range.First} to {range.Last}");
        }
    }
}
