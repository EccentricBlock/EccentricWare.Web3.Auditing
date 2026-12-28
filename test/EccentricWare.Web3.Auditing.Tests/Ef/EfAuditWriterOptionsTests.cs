using System.Reflection;
using EccentricWare.Web3.Auditing.EntityFrameworkCore;

namespace EccentricWare.Web3.Auditing.Tests.Ef;

/// <summary>Defaults and validation of <see cref="EfAuditWriterOptions"/> and the constructor of <see cref="EfAuditWriter{TContext}"/>.</summary>
[TestClass]
public sealed class EfAuditWriterOptionsTests
{
    // The factory is never used by these tests: validation happens before anything is created.
    private static readonly TestContextFactory Unused = new(_ => throw new InvalidOperationException("not used"));

    private static EfAuditWriter<AuditTestContext> Make(EfAuditWriterOptions options) => new(Unused, options);

    [TestMethod]
    [Timeout(60_000)]
    public void TheDefaults_AreTheDocumentedOnes()
    {
        EfAuditWriterOptions options = new();

        Assert.IsNull(options.WriterId);
        Assert.AreEqual(4096, options.MaxEventBytes);
        Assert.AreEqual(1, options.MaxConcurrentWrites);
        Assert.AreEqual(32, options.MaxWaitingWrites);
        Assert.AreEqual(TimeSpan.FromSeconds(5), options.CommandTimeout);
        Assert.AreEqual(TimeSpan.FromSeconds(5), options.ResolutionTimeout);
        Assert.IsFalse(options.AssertDurableCommit, "durability is never asserted by default");
        Assert.IsFalse(options.StrictDurabilityCheck, "the PostgreSQL check is opt-in");
        Assert.AreEqual(EfAuditWriterOptions.DefaultMaxEventBytes, options.MaxEventBytes);
        Assert.AreEqual(EfAuditWriterOptions.DefaultMaxConcurrentWrites, options.MaxConcurrentWrites);
        Assert.AreEqual(EfAuditWriterOptions.DefaultMaxWaitingWrites, options.MaxWaitingWrites);
        Assert.AreEqual(EfAuditWriterOptions.DefaultTimeoutSeconds, (int)options.CommandTimeout.TotalSeconds);
        Assert.AreEqual(MemoryAuditWriterOptions.DefaultMaxEventBytes, EfAuditWriterOptions.DefaultMaxEventBytes, "the same per-event default as the other writers");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void ARealisticConfiguration_IsAccepted()
    {
        _ = Make(new EfAuditWriterOptions { WriterId = "ef:main-store", MaxEventBytes = 8192, MaxConcurrentWrites = 4, MaxWaitingWrites = 0, CommandTimeout = TimeSpan.FromSeconds(30), ResolutionTimeout = TimeSpan.FromSeconds(2), AssertDurableCommit = true });
    }

    [TestMethod]
    [Timeout(60_000)]
    public void NullArguments_AreRejected()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new EfAuditWriter<AuditTestContext>(null!, new EfAuditWriterOptions()));
        Assert.ThrowsExactly<ArgumentNullException>(() => new EfAuditWriter<AuditTestContext>(Unused, null!));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void MaxEventBytes_BelowTheSmallestValidEvent_IsRejected_AndTheMinimumIsAccepted()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(new EfAuditWriterOptions { MaxEventBytes = MemoryAuditWriterOptions.MinimumEventBytes - 1 }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(new EfAuditWriterOptions { MaxEventBytes = 0 }));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(new EfAuditWriterOptions { MaxEventBytes = -1 }));
        _ = Make(new EfAuditWriterOptions { MaxEventBytes = MemoryAuditWriterOptions.MinimumEventBytes });
        _ = Make(new EfAuditWriterOptions { MaxEventBytes = int.MaxValue });
    }

    [TestMethod]
    [Timeout(60_000)]
    public void MaxConcurrentWrites_MustBePositive()
    {
        // The parameter name proves the option check ran, not the semaphore's own argument check.
        Assert.AreEqual(nameof(EfAuditWriterOptions.MaxConcurrentWrites), Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(new EfAuditWriterOptions { MaxConcurrentWrites = 0 })).ParamName);
        Assert.AreEqual(nameof(EfAuditWriterOptions.MaxConcurrentWrites), Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(new EfAuditWriterOptions { MaxConcurrentWrites = -1 })).ParamName);
        _ = Make(new EfAuditWriterOptions { MaxConcurrentWrites = 1 });
    }

    [TestMethod]
    [Timeout(60_000)]
    public void MaxWaitingWrites_MayBeZero_ButNotNegative()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(new EfAuditWriterOptions { MaxWaitingWrites = -1 }));
        _ = Make(new EfAuditWriterOptions { MaxWaitingWrites = 0 });
    }

    [TestMethod]
    [Timeout(60_000)]
    public async Task TheLargestLimits_DoNotOverflowTheAdmissionCount_AndAWriteStillWorks()
    {
        using SqliteFile file = new SqliteFile().CreateSchema();
        EfAuditWriter<AuditTestContext> writer = EfAuditWriterReceiptTests.NewWriter(file.NewFactory(), new EfAuditWriterOptions { MaxConcurrentWrites = int.MaxValue, MaxWaitingWrites = int.MaxValue });

        AuditReceipt receipt = await writer.WriteAsync(TestEvents.Numbered(1), CancellationToken.None);

        Assert.AreEqual(AuditReceiptStatus.Committed, receipt.Status, "an overflowed limit would be negative and refuse every write");
    }

    [TestMethod]
    [DataRow(nameof(EfAuditWriterOptions.CommandTimeout))]
    [DataRow(nameof(EfAuditWriterOptions.ResolutionTimeout))]
    public void ATimeout_MustBePositive_AndFitATimer(string property)
    {
        EfAuditWriterOptions With(TimeSpan value) => property == nameof(EfAuditWriterOptions.CommandTimeout)
            ? new EfAuditWriterOptions { CommandTimeout = value }
            : new EfAuditWriterOptions { ResolutionTimeout = value };

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(With(TimeSpan.Zero)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(With(TimeSpan.FromSeconds(-1))));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(With(Timeout.InfiniteTimeSpan)), "an infinite timeout is not allowed: every wait is bounded");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Make(With(TimeSpan.FromMilliseconds((double)int.MaxValue + 1))));
        _ = Make(With(TimeSpan.FromMilliseconds(1)));
        _ = Make(With(TimeSpan.FromMilliseconds(int.MaxValue)));
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("ef:main-store")]
    [DataRow("a")]
    public void AValidWriterId_IsUsedOnReceipts(string id)
    {
        Assert.AreEqual(id, Make(new EfAuditWriterOptions { WriterId = id }).WriterId);
    }

    [TestMethod]
    [Timeout(60_000)]
    [DataRow("")]
    [DataRow("has space")]
    [DataRow("quote\"d")]
    [DataRow("password-store")]
    public void AWriterIdThatBreaksTheIdentifierRules_IsRejected(string id)
    {
        Assert.ThrowsExactly<ArgumentException>(() => Make(new EfAuditWriterOptions { WriterId = id }));
    }

    [TestMethod]
    [Timeout(60_000)]
    public void TheOptions_AreInitOnly_SoTheyCannotChangeAfterTheWriterReadsThem()
    {
        PropertyInfo[] properties = typeof(EfAuditWriterOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance);

        Assert.IsNotEmpty(properties);
        foreach (PropertyInfo property in properties)
        {
            Assert.IsTrue(property.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(System.Runtime.CompilerServices.IsExternalInit)), property.Name);
        }
    }
}
