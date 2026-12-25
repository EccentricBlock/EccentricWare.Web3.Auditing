using System.Diagnostics.CodeAnalysis;
using Microsoft.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.EntityFrameworkCore;

/// <summary>Maps the audit table into a host's model.</summary>
public static class Web3AuditModelBuilderExtensions
{
    /// <summary>
    /// Applies the one entity configuration for <see cref="Web3AuditRecord"/> (table <c>web3_audit_events</c>). Call it from
    /// <c>OnModelCreating</c> after <c>base.OnModelCreating(modelBuilder)</c>. It needs no base class, interceptor or second table, and it
    /// never creates the schema: the host owns its migrations.
    /// </summary>
    /// <param name="modelBuilder">The model builder of the host's context.</param>
    /// <returns><paramref name="modelBuilder"/>, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="modelBuilder"/> is <see langword="null"/>.</exception>
    [RequiresUnreferencedCode("EF Core is not trim safe. A Native AOT host needs a compiled model.")]
    [RequiresDynamicCode("EF Core is not Native AOT safe. A Native AOT host needs a compiled model.")]
    public static ModelBuilder AddWeb3Auditing(this ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        return modelBuilder.ApplyConfiguration(new Web3AuditRecordConfiguration());
    }
}
