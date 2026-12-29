using System.Data.Common;

namespace EccentricWare.Web3.Auditing;

/// <summary>
/// What of an exception may reach a log: its type name and, of a database exception, its codes. Never its message, data, stack
/// trace or inner text, which can quote stored values (a PostgreSQL unique violation puts the key values in its detail).
/// </summary>
internal static class LoggedException
{
    // EF Core and an execution strategy wrap the provider's exception a level or two deep. The bound stops a self-referring chain.
    private const int Depth = 8;

    public static (string? Type, int? ErrorCode, string? SqlState) Describe(Exception? error)
    {
        Exception? current = error;
        for (int i = 0; i < Depth && current is not null; i++, current = current.InnerException)
        {
            if (current is DbException database)
            {
                return (database.GetType().Name, database.ErrorCode, Code(database.SqlState));
            }
        }

        // No database exception: the type that was thrown. What it wraps is not reliably the better name (.NET puts an IOException
        // inside an UnauthorizedAccessException).
        return (error?.GetType().Name, null, null);
    }

    // Only a value with the shape of a SQLSTATE, five ASCII letters or digits of either case, is passed on. Anything else a
    // provider puts there is dropped.
    private static string? Code(string? state) => state is { Length: 5 } && state.All(char.IsAsciiLetterOrDigit) ? state : null;
}
