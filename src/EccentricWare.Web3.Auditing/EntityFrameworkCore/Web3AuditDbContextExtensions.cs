using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>Stages audit rows on a host's own context.</summary>
public static class Web3AuditDbContextExtensions
{
    /// <summary>
    /// Builds the row for <paramref name="entry"/> and tracks it on <paramref name="context"/> as an added entity. Nothing is saved and
    /// there is no receipt: the row is stored when the caller calls <c>SaveChanges</c>, in the caller's transaction, and an outer
    /// rollback discards it. Staging is therefore never evidence that anything was committed. There is no per-event size limit here,
    /// because a limit belongs to a writer. Use <see cref="EfAuditWriter{TContext}"/> for an independent write that returns a receipt.
    /// </summary>
    /// <param name="context">The host's context, whose model includes <see cref="Web3AuditRecord"/> (see <see cref="Web3AuditModelBuilderExtensions.AddWeb3Auditing"/>).</param>
    /// <param name="entry">The event to stage.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The model does not include <see cref="Web3AuditRecord"/>, or a row with the same scope and event ID is already tracked.</exception>
    [RequiresUnreferencedCode("EF Core is not trim safe. A Native AOT host needs a compiled model.")]
    [RequiresDynamicCode("EF Core is not Native AOT safe. A Native AOT host needs a compiled model.")]
    public static void StageWeb3Audit(this DbContext context, Web3AuditEvent entry)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(entry);
        context.Set<Web3AuditRecord>().Add(Web3AuditRecord.From(entry));
    }
}
