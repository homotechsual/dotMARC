using DotMarc.Dns;
using DotMarc.Data;
using DotMarc.Ingestion;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace DotMarc.Tests.Ingestion;

[Collection("Postgres")]
public sealed class DkimCheckCycleTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public DkimCheckCycleTests(PostgresContainerFixture fixture) => _fixture = fixture;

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
    public async Task ExplicitNoSendingUsesNoSenderExpectationAndPersistsConfirmedAbsence()
    {
        await using var context = CreateContext();
        var domain = new Domain { Name = "parked.example", SendingProhibited = true, SpfCheckStatus = SpfCheckStatus.NullSpf, DkimSelectors = ["old"] };
        context.Domains.Add(domain);
        await context.SaveChangesAsync();
        var checker = new FakeDkimDnsChecker { Result = new(DkimCheckStatus.NoSendingKeys, "Confirmed absence") };
        await CreateService(context).RunDkimCheckCycleAsync(context, checker, CancellationToken.None);
        Assert.True(checker.ExpectsNoSenders);
        await using var verify = CreateContext();
        Assert.Equal(DkimCheckStatus.NoSendingKeys, (await verify.Domains.SingleAsync()).DkimCheckStatus);
    }

    [Theory]
    [InlineData(SpfCheckStatus.Ok, SpfCheckStatus.NullSpf)]
    [InlineData(SpfCheckStatus.NullSpf, SpfCheckStatus.Ok)]
    public async Task ChangingSpfDoesNotChangeDkimExpectation(SpfCheckStatus previous, SpfCheckStatus current)
    {
        var domain = new Domain { Name = "changing.example", SpfCheckStatus = previous, DkimCheckedUtc = DateTimeOffset.UtcNow };
        await PollingService.RunSingleSpfCheckAsync(domain, new FakeSpfDnsChecker { Result = new(current, null) }, CancellationToken.None);
        Assert.NotNull(domain.DkimCheckedUtc);
        var checker = new FakeDkimDnsChecker();
        domain.DkimSelectors = ["active"];
        await PollingService.RunSingleDkimCheckAsync(domain, checker, default);
        Assert.False(checker.ExpectsNoSenders);
    }

    [Fact]
    public async Task FailedNullDomainLookupKeepsPreviousResultAndTimestamp()
    {
        await using var context = CreateContext();
        var lastCheck = DateTimeOffset.UtcNow.AddDays(-2);
        context.Domains.Add(new Domain { Name = "parked.example", SpfCheckStatus = SpfCheckStatus.NullSpf, DkimSelectors = ["old"], DkimCheckStatus = DkimCheckStatus.UnexpectedSendingKey, DkimCheckedUtc = lastCheck });
        await context.SaveChangesAsync();
        var handler = new FakeHttpMessageHandler { ResponseBody = """{"Status":2}""" };
        var checker = new DkimDnsChecker(new HttpClient(handler) { BaseAddress = new Uri("https://cloudflare-dns.com/") });
        await CreateService(context).RunDkimCheckCycleAsync(context, checker, CancellationToken.None);
        await using var verify = CreateContext();
        var domain = await verify.Domains.SingleAsync();
        Assert.Equal(DkimCheckStatus.UnexpectedSendingKey, domain.DkimCheckStatus);
        Assert.Equal(lastCheck.ToUnixTimeMilliseconds(), domain.DkimCheckedUtc!.Value.ToUnixTimeMilliseconds());
        Assert.NotNull(domain.DkimCheckFailedUtc);
    }

    [Fact]
    public async Task RunDkimCheckCycleAsync_ChecksADomainNeverCheckedBefore()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow, DkimSelectors = ["selector1"] });
        await context.SaveChangesAsync();

        var checker = new FakeDkimDnsChecker { Result = new(DkimCheckStatus.Missing, "No DKIM record") };
        var service = CreateService(context);
        await service.RunDkimCheckCycleAsync(context, checker, CancellationToken.None);

        Assert.Contains("contoso.io", checker.CheckedDomains);
        var domain = context.Domains.Single();
        Assert.Equal(DkimCheckStatus.Missing, domain.DkimCheckStatus);
        Assert.NotNull(domain.DkimCheckedUtc);
    }

    [Fact]
    public async Task RunDkimCheckCycleAsync_SkipsADomainCheckedRecently()
    {
        using var context = CreateContext();
        var recentCheck = DateTimeOffset.UtcNow.AddHours(-1);
        context.Domains.Add(new Domain
        {
            Name = "contoso.io",
            FirstSeenUtc = DateTimeOffset.UtcNow,
            DkimSelectors = ["selector1"],
            DkimCheckStatus = DkimCheckStatus.Ok,
            DkimCheckedUtc = recentCheck
        });
        await context.SaveChangesAsync();

        var checker = new FakeDkimDnsChecker();
        var service = CreateService(context);
        await service.RunDkimCheckCycleAsync(context, checker, CancellationToken.None);

        Assert.Empty(checker.CheckedDomains);
        Assert.Equal(recentCheck, context.Domains.Single().DkimCheckedUtc);
    }

    [Fact]
    public async Task RecentFailedRecheckIsRetriedAndCleared()
    {
        await using var context = CreateContext();
        context.Domains.Add(new Domain
        {
            Name = "contoso.io", DkimSelectors = ["selector1"], DkimCheckStatus = DkimCheckStatus.Ok,
            DkimCheckedUtc = DateTimeOffset.UtcNow.AddHours(-1), DkimCheckFailedUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        await context.SaveChangesAsync();
        var checker = new FakeDkimDnsChecker();
        await CreateService(context).RunDkimCheckCycleAsync(context, checker, CancellationToken.None);
        Assert.Contains("contoso.io", checker.CheckedDomains);
        await using var verify = CreateContext();
        Assert.Null((await verify.Domains.SingleAsync()).DkimCheckFailedUtc);
    }

    [Fact]
    public async Task RunDkimCheckCycleAsync_LeavesStatusUnchanged_WhenTheCheckItselfThrows()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain
        {
            Name = "contoso.io",
            FirstSeenUtc = DateTimeOffset.UtcNow,
            DkimSelectors = ["selector1"],
            DkimCheckStatus = DkimCheckStatus.Missing
        });
        await context.SaveChangesAsync();

        var checker = new FakeDkimDnsChecker { ShouldThrow = true };
        var service = CreateService(context);
        await service.RunDkimCheckCycleAsync(context, checker, CancellationToken.None);

        using var verify = CreateContext();
        var verifyDomain = verify.Domains.Single();
        Assert.Equal(DkimCheckStatus.Missing, verifyDomain.DkimCheckStatus);
        Assert.Null(verifyDomain.DkimCheckedUtc);
    }

    [Fact]
    public async Task RunDkimCheckCycleAsync_SkipsEntirely_WhenAnotherInstanceHoldsTheLock()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow, DkimSelectors = ["selector1"] });
        await context.SaveChangesAsync();

        await using var lockConnection = new NpgsqlConnection(_connectionString);
        await lockConnection.OpenAsync();
        await using var lockTransaction = await lockConnection.BeginTransactionAsync();
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", PollingService.DkimCheckLeaderLockKey);
            await lockCommand.ExecuteNonQueryAsync();
        }

        var checker = new FakeDkimDnsChecker();
        var service = CreateService(context);
        await service.RunDkimCheckCycleAsync(context, checker, CancellationToken.None);

        Assert.Empty(checker.CheckedDomains);

        await lockTransaction.RollbackAsync();
    }

    [Fact]
    public async Task RunDkimCheckCycleAsync_SetsNotConfigured_WhenNoSelectorsAreConfigured()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        await context.SaveChangesAsync();

        var checker = new FakeDkimDnsChecker { Result = new(DkimCheckStatus.Ok, null) };
        var service = CreateService(context);
        await service.RunDkimCheckCycleAsync(context, checker, CancellationToken.None);

        Assert.Empty(checker.CheckedDomains); // short-circuited before ever calling the checker
        var domain = context.Domains.Single();
        Assert.Equal(DkimCheckStatus.NotConfigured, domain.DkimCheckStatus);
        Assert.NotNull(domain.DkimCheckedUtc);
    }

    [Fact]
    public async Task RunDkimCheckCycleAsync_PassesTheStoredRecordsToTheCheck()
    {
        using var context = CreateContext();
        var domain = new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow, DkimSelectors = ["google"] };
        domain.DkimRecords.Add(new DomainDkimRecord { Selector = "google", RecordType = DkimRecordType.Txt, Value = "v=DKIM1; p=ABC" });
        context.Domains.Add(domain);
        await context.SaveChangesAsync();
        var checker = new FakeDkimDnsChecker();

        await CreateService(context).RunDkimCheckCycleAsync(context, checker, CancellationToken.None);

        Assert.Equal([new DkimExpectedRecord("google", DkimRecordType.Txt, "v=DKIM1; p=ABC")], checker.LastExpectedRecords);
    }
}
