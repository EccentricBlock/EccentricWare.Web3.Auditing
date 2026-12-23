namespace EccentricWare.Web3.Auditing.Tests.TestSupport;

/// <summary>
/// Returns a writer as an <see cref="IAuditWriter"/>. The default interface members (<c>WriterId</c>, <c>Durability</c>) exist only
/// on an interface reference, so a test that checks what a host would see goes through this instead of the concrete type.
/// </summary>
internal static class ViaInterface
{
    public static IAuditWriter Of(IAuditWriter writer) => writer;
}
