using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

// The writer's resolution read, whose result is a string anyway. A compiled query works with the first model it runs on and throws on
// any other, so the writer keeps one delegate per model: a factory can return contexts with different models (a schema per tenant,
// for example).
internal static class AuditCompiledQueries<TContext>
    where TContext : DbContext
{
    // The record of one key. The host's query filters are ignored: the INSERT and the primary key take no notice of them, and a row they
    // hid would be reported as absent. The key holds the scope of the event written, so the read reaches no other key's row.
    internal static Func<TContext, string, string, CancellationToken, Task<string?>> Record() =>
        EF.CompileAsyncQuery((TContext db, string scope, string eventId, CancellationToken cancellationToken) =>
            db.Set<Web3AuditRecord>().IgnoreQueryFilters().AsNoTracking().Where(r => r.Scope == scope && r.EventId == eventId).Select(r => r.Record).FirstOrDefault());
}
