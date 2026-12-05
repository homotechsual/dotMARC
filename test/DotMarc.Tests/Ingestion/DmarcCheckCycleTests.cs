using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.Ingestion;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace DotMarc.Tests.Ingestion;

[Collection("Postgres")]
public sealed class DmarcCheckCycleTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public DmarcCheckCycleTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        (_connectionString, _cleanup) = await _fixture.CreateDatabaseAsync();
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_cleanup is not null)
        {
            await _cleanup.DisposeAsync();
        }
    }

    private DotMarcDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(_connectionString).Options);

    private static PollingService CreateService(DotMarcDbContext context) =>
        new(new FakeGraphMailboxClient(), context, NullLogger<PollingService>.Instance);

    [Fact]
    public async Task OptionalReportingChecksPolicyWithoutRequiringUnusedReportingAuthorization()
    {
        var domain = new Domain { Name = "parked.example", RequireDmarcReporting = false, SpfCheckStatus = SpfCheckStatus.NullSpf };
        var checker = new FakeDmarcDnsChecker();
        await PollingService.RunSingleDmarcCheckAsync(domain, checker, "reports@example.com", CancellationToken.None);
        Assert.False(checker.ExpectsReports);
        await PollingService.RunSingleDmarcAuthorizationCheckAsync(domain, checker, "reports@example.com", CancellationToken.None);
        Assert.Empty(checker.AuthorizationCheckedDomains);
        Assert.Equal(DmarcAuthorizationCheckStatus.NotApplicable, domain.DmarcAuthorizationCheckStatus);
    }

    [Fact]
    public async Task NullSpfKeepsReportingAndOptionalReportingStillChecksConfiguredExternalDestinations()
    {
        var domain = new Domain { Name = "sender.example", SpfCheckStatus = SpfCheckStatus.NullSpf };
        var checker = new FakeDmarcDnsChecker { AuthorizationResult = new(DmarcAuthorizationCheckStatus.Missing, "Missing external authorization") };
        await PollingService.RunSingleDmarcCheckAsync(domain, checker, "reports@example.com", default);
        Assert.True(checker.ExpectsReports);
        domain.RequireDmarcReporting = false;
        domain.DmarcRecords = ["v=DMARC1; p=reject; rua=mailto:external@collector.example"];
        await PollingService.RunSingleDmarcAuthorizationCheckAsync(domain, checker, "reports@example.com", default);
        Assert.Single(checker.AuthorizationCheckedDomains);
        Assert.Equal(DmarcAuthorizationCheckStatus.Missing, domain.DmarcAuthorizationCheckStatus);
    }

    [Fact]
    public async Task AuthorizationRefreshesAfterANewerDmarcObservation()
    {
        await using var context = CreateContext();
        context.Domains.Add(new Domain
        {
            Name = "contoso.io", DmarcRecords = ["v=DMARC1; p=reject; rua=mailto:reports@example.net"],
            DmarcCheckedUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
            DmarcAuthorizationCheckedUtc = DateTimeOffset.UtcNow.AddHours(-1),
            DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.Ok
        });
        await context.SaveChangesAsync();
        var checker = new FakeDmarcDnsChecker();
        await CreateService(context).RunDmarcAuthorizationCheckCycleAsync(context, checker, "reports@example.net", CancellationToken.None);
        Assert.Contains("contoso.io", checker.AuthorizationCheckedDomains);
        await using var verify = CreateContext();
        var domain = await verify.Domains.SingleAsync();
        Assert.True(domain.DmarcAuthorizationCheckedUtc >= domain.DmarcCheckedUtc);
    }

    [Fact]
    public async Task FailedAuthorizationAndTlsLookupsPreserveEvidenceAndAreRetried()
    {
        await using var context = CreateContext();
        var old = DateTimeOffset.UtcNow.AddHours(-25);
        context.Domains.Add(new Domain
        {
            Name = "contoso.io", DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.Ok,
            DmarcAuthorizationCheckedUtc = old, TlsrptCheckStatus = TlsrptCheckStatus.Ok, TlsrptCheckedUtc = old
        });
        await context.SaveChangesAsync();
        var auth = new FakeDmarcDnsChecker { AuthorizationShouldThrow = true };
        var tls = new FakeTlsrptDnsChecker { ShouldThrow = true };
        var service = CreateService(context);
        await service.RunDmarcAuthorizationCheckCycleAsync(context, auth, "reports@example.net", default);
        await service.RunTlsrptCheckCycleAsync(context, tls, "reports@example.net", default);
        await using (var verify = CreateContext())
        {
            var domain = await verify.Domains.SingleAsync();
            Assert.Equal(DmarcAuthorizationCheckStatus.Ok, domain.DmarcAuthorizationCheckStatus);
            Assert.Equal(TlsrptCheckStatus.Ok, domain.TlsrptCheckStatus);
            Assert.NotNull(domain.DmarcAuthorizationCheckFailedUtc);
            Assert.NotNull(domain.TlsrptCheckFailedUtc);
        }
        auth.AuthorizationShouldThrow = false;
        tls.ShouldThrow = false;
        await service.RunDmarcAuthorizationCheckCycleAsync(context, auth, "reports@example.net", default);
        await service.RunTlsrptCheckCycleAsync(context, tls, "reports@example.net", default);
        await using var final = CreateContext();
        var refreshed = await final.Domains.SingleAsync();
        Assert.Null(refreshed.DmarcAuthorizationCheckFailedUtc);
        Assert.Null(refreshed.TlsrptCheckFailedUtc);
    }

    [Fact]
    public async Task RunDmarcCheckCycleAsync_ChecksADomainNeverCheckedBefore()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync();

        var checker = new FakeDmarcDnsChecker { Result = new DmarcCheckResult(DmarcCheckStatus.MissingOwnRecord, "No TXT record found at _dmarc.contoso.io") };
        var service = CreateService(context);
        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        Assert.Contains("contoso.io", checker.CheckedDomains);
        var domain = context.Domains.Single();
        Assert.Equal(DmarcCheckStatus.MissingOwnRecord, domain.DmarcCheckStatus);
        Assert.Equal("No TXT record found at _dmarc.contoso.io", domain.DmarcCheckDetail);
        Assert.NotNull(domain.DmarcCheckedUtc);
    }

    [Fact]
    public async Task RunDmarcCheckCycleAsync_SkipsADomainCheckedRecently()
    {
        using var context = CreateContext();
        var recentCheck = DateTimeOffset.UtcNow.AddHours(-1);
        context.Domains.Add(new Domain
        {
            Name = "contoso.io",
            FirstSeenUtc = DateTimeOffset.UtcNow,
            DmarcCheckStatus = DmarcCheckStatus.Ok,
            DmarcCheckedUtc = recentCheck
        });
        await context.SaveChangesAsync();

        var checker = new FakeDmarcDnsChecker();
        var service = CreateService(context);
        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        Assert.Empty(checker.CheckedDomains);
        Assert.Equal(recentCheck, context.Domains.Single().DmarcCheckedUtc);
    }

    [Fact]
    public async Task RunDmarcCheckCycleAsync_RechecksADomainCheckedMoreThan24HoursAgo()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain
        {
            Name = "contoso.io",
            FirstSeenUtc = DateTimeOffset.UtcNow,
            DmarcCheckStatus = DmarcCheckStatus.MissingOwnRecord,
            DmarcCheckedUtc = DateTimeOffset.UtcNow.AddHours(-25)
        });
        await context.SaveChangesAsync();

        var checker = new FakeDmarcDnsChecker { Result = new DmarcCheckResult(DmarcCheckStatus.Ok, null) };
        var service = CreateService(context);
        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        Assert.Contains("contoso.io", checker.CheckedDomains);
        Assert.Equal(DmarcCheckStatus.Ok, context.Domains.Single().DmarcCheckStatus);
    }

    [Fact]
    public async Task RunDmarcCheckCycleAsync_LeavesStatusUnchanged_WhenTheCheckItselfThrows()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain
        {
            Name = "contoso.io",
            FirstSeenUtc = DateTimeOffset.UtcNow,
            DmarcCheckStatus = DmarcCheckStatus.MissingOwnRecord,
            DmarcCheckDetail = "No TXT record found at _dmarc.contoso.io"
        });
        await context.SaveChangesAsync();

        var checker = new FakeDmarcDnsChecker { ShouldThrow = true };
        var service = CreateService(context);
        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        using var verify = CreateContext();
        var verifyDomain = verify.Domains.Single();
        Assert.Equal(DmarcCheckStatus.MissingOwnRecord, verifyDomain.DmarcCheckStatus);
        Assert.Equal("No TXT record found at _dmarc.contoso.io", verifyDomain.DmarcCheckDetail);
        Assert.Null(verifyDomain.DmarcCheckedUtc);
        Assert.NotNull(verifyDomain.DmarcCheckFailedUtc);
    }

    [Fact]
    public async Task RunDmarcCheckCycleAsync_SkipsEntirely_WhenAnotherInstanceHoldsTheLock()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync();

        await using var lockConnection = new NpgsqlConnection(_connectionString);
        await lockConnection.OpenAsync();
        await using var lockTransaction = await lockConnection.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", PollingService.DmarcCheckLeaderLockKey);
            await lockCommand.ExecuteNonQueryAsync();
        }

        var checker = new FakeDmarcDnsChecker();
        var service = CreateService(context);
        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        Assert.Empty(checker.CheckedDomains);

        await lockTransaction.RollbackAsync();
    }

    [Fact]
    public async Task RunTlsrptCheckCycleAsync_ChecksAndStoresStatusForADomainNeverCheckedBefore()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync();

        var checker = new FakeTlsrptDnsChecker { Result = new TlsrptCheckResult(TlsrptCheckStatus.MissingOwnRecord, "No TXT record found at _smtp._tls.contoso.io") };
        var service = CreateService(context);
        await service.RunTlsrptCheckCycleAsync(context, checker, "tlsrpt@reports.example", CancellationToken.None);

        var domain = context.Domains.Single();
        Assert.Contains("contoso.io", checker.CheckedDomains);
        Assert.Equal(TlsrptCheckStatus.MissingOwnRecord, domain.TlsrptCheckStatus);
        Assert.NotNull(domain.TlsrptCheckedUtc);
    }

    [Fact]
    public async Task RunDmarcCheckCycleAsync_StoresThePolicy_AndClearsItWhenTheRecordGoes()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync();
        var checker = new FakeDmarcDnsChecker { Result = new(DmarcCheckStatus.Ok, null, new DmarcPolicyTags(DmarcPolicyLevel.Reject, DmarcPolicyLevel.Quarantine, 50)) };
        var service = CreateService(context);

        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        var domain = context.Domains.Single();
        Assert.Equal((DmarcPolicyLevel.Reject, DmarcPolicyLevel.Quarantine, 50), (domain.DmarcPolicy!.Value, domain.DmarcSubdomainPolicy!.Value, domain.DmarcPercent!.Value));

        domain.DmarcCheckedUtc = DateTimeOffset.UtcNow.AddDays(-2);
        await context.SaveChangesAsync();
        checker.Result = new(DmarcCheckStatus.MissingOwnRecord, "No TXT record found at _dmarc.contoso.io");
        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        Assert.Null(domain.DmarcPolicy);
        Assert.Null(domain.DmarcSubdomainPolicy);
        Assert.Null(domain.DmarcPercent);
    }

    [Fact]
    public async Task RunDmarcCheckCycleAsync_StoresTheAnalysis_AndClearsItWhenTheRecordGoes()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync();
        var analysis = DmarcRecordAnalysis.Analyse(["v=DMARC1; p=none; p=reject; sp=quarantine; np=reject; pct=50; t=y", "v=DMARC2; p=none"]);
        var policy = new DmarcPolicyTags(analysis.Policy!.Value, analysis.EffectiveSubdomainPolicy!.Value, analysis.Percent!.Value);
        var checker = new FakeDmarcDnsChecker { Result = new(DmarcCheckStatus.Misconfigured, "problem", policy, analysis) };
        var service = CreateService(context);

        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        var domain = await CreateContext().Domains.SingleAsync();
        Assert.Equal((DmarcPolicyLevel.Reject, DmarcPolicyLevel.Quarantine, 50), (domain.DmarcPolicy!.Value, domain.DmarcSubdomainPolicy!.Value, domain.DmarcPercent!.Value));
        Assert.Equal(DmarcPolicyLevel.Reject, domain.DmarcNonExistentSubdomainPolicy);
        Assert.True(domain.DmarcTesting);
        Assert.Equal(["v=DMARC1; p=none; p=reject; sp=quarantine; np=reject; pct=50; t=y", "v=DMARC2; p=none"], domain.DmarcRecords);
        Assert.Contains("RepeatedTag:p", domain.DmarcProblems);
        Assert.Contains("ObsoleteTag:pct", domain.DmarcProblems);
        Assert.Contains("TestingMode", domain.DmarcProblems);

        var tracked = context.Domains.Single();
        tracked.DmarcCheckedUtc = DateTimeOffset.UtcNow.AddDays(-2);
        await context.SaveChangesAsync();
        checker.Result = new(DmarcCheckStatus.MissingOwnRecord, "No TXT record found at _dmarc.contoso.io");
        await service.RunDmarcCheckCycleAsync(context, checker, "rua.dmarc@mjco.uk", CancellationToken.None);

        var cleared = await CreateContext().Domains.SingleAsync();
        Assert.Null(cleared.DmarcNonExistentSubdomainPolicy);
        Assert.False(cleared.DmarcTesting);
        Assert.Empty(cleared.DmarcRecords);
        Assert.Empty(cleared.DmarcProblems);
    }
}
