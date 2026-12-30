using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

// How the writer and the reader give a context back to the host's factory.
internal static class AuditContextRelease
{
    // The receipt or the status is already decided by now: a failure to close or dispose must not change it or escape.
    //
    // closeConnection matches an opening, which EF Core counts: a pooled context returned asynchronously keeps the count, so an
    // unmatched one would keep that context's connection open after every later query. Closing a connection that was never opened
    // does nothing.
    internal static async ValueTask ReleaseQuietlyAsync(DbContext context, bool closeConnection)
    {
        if (closeConnection)
        {
            try
            {
                await context.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Deliberately ignored: see above.
            }
        }

        try
        {
            await context.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Deliberately ignored: see above.
        }
    }
}
