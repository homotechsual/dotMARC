using DotMarc.Data;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using MudBlazor;
using Xunit;

namespace DotMarc.Tests.Data;

[Collection("Postgres")]
public sealed class DotMarcDbContextTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public DotMarcDbContextTests(PostgresContainerFixture fixture) => _fixture = fixture;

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

    private DotMarcDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<DotMarcDbContext>()
            .UseNpgsql(_connectionString)
            .Options;
        return new DotMarcDbContext(options);
    }

    private async Task SeedReportWithRawXmlAsync(string rawXml)
    {
        await using var context = CreateContext();
        var domain = new Domain { Name = "contoso.io", IsMonitored = true, FirstSeenUtc = DateTimeOffset.UtcNow };
        context.Reports.Add(new Report
        {
            Domain = domain,
            ReportingOrg = "google.com",
            ReportId = "raw-1",
            DateRangeBeginUtc = DateTimeOffset.UtcNow.AddDays(-1),
            DateRangeEndUtc = DateTimeOffset.UtcNow,
            RawXml = rawXml,
            ReceivedUtc = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
    }

    [Fact]
    public async Task Reports_DoNotSelectTheRawXmlColumn_UnlessTheQueryIncludesIt()
    {
        // The raw XML is the widest column and nothing on the dashboard, domain pages or alerting
        // reads it, so ordinary report queries (including the graph loads those pages do) must not
        // select it.
        await using var context = CreateContext();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);

        var plainReports = context.Reports.AsNoTracking().ToQueryString();
        var dashboardGraph = context.Domains
            .AsNoTracking()
            .Include(d => d.Reports.Where(r => r.ReceivedUtc >= cutoff))
            .ThenInclude(r => r.Records)
            .ThenInclude(rec => rec.AuthDetails)
            .AsSplitQuery()
            .ToQueryString();
        var withRaw = context.Reports.AsNoTracking().Include(r => r.Raw).ToQueryString();

        Assert.DoesNotContain("\"RawXml\"", plainReports);
        Assert.DoesNotContain("\"RawXml\"", dashboardGraph);
        Assert.Contains("\"RawXml\"", withRaw);
    }

    [Fact]
    public async Task ReportRawXml_RoundTripsWhenIncluded_AndFailsLoudlyWhenItWasNotLoaded()
    {
        await SeedReportWithRawXmlAsync("<feedback>original</feedback>");

        await using var context = CreateContext();

        var notLoaded = await context.Reports.AsNoTracking().SingleAsync();
        Assert.Null(notLoaded.Raw);
        var failure = Assert.Throws<InvalidOperationException>(() => notLoaded.RawXml);
        Assert.Contains("Include(r => r.Raw)", failure.Message);

        var loaded = await context.Reports.AsNoTracking().Include(r => r.Raw).SingleAsync();
        Assert.Equal("<feedback>original</feedback>", loaded.RawXml);
    }

    [Fact]
    public async Task UpdatingAReportWithoutItsRawXmlLoaded_LeavesTheStoredXmlIntact()
    {
        // The auth-detail backfill and similar code update a report's other columns without ever
        // loading the raw XML; that must not blank or drop it.
        await SeedReportWithRawXmlAsync("<feedback>keep me</feedback>");

        await using (var context = CreateContext())
        {
            var report = await context.Reports.SingleAsync();
            report.AuthDetailBackfilledUtc = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync();
        }

        await using var verify = CreateContext();
        var reloaded = await verify.Reports.AsNoTracking().Include(r => r.Raw).SingleAsync();
        Assert.NotNull(reloaded.AuthDetailBackfilledUtc);
        Assert.Equal("<feedback>keep me</feedback>", reloaded.RawXml);
    }

    [Fact]
    public async Task DeletingADomain_RemovesItsReports_EvenWhenTheirRawXmlWasNeverLoaded()
    {
        await SeedReportWithRawXmlAsync("<feedback/>");

        await using (var context = CreateContext())
        {
            var domain = await context.Domains.Include(d => d.Reports).SingleAsync();
            context.Domains.Remove(domain);
            await context.SaveChangesAsync();
        }

        await using var verify = CreateContext();
        Assert.Empty(await verify.Reports.ToListAsync());
    }

    [Fact]
    public void CanInsertAndQuery_DomainWithReportAndRecords()
    {
        using (var context = CreateContext())
        {
            var domain = new Domain
            {
                Name = "contoso.io",
                IsMonitored = true,
                FirstSeenUtc = DateTimeOffset.UtcNow
            };
            var report = new Report
            {
                Domain = domain,
                ReportingOrg = "google.com",
                ReportId = "123",
                DateRangeBeginUtc = DateTimeOffset.UtcNow.AddDays(-1),
                DateRangeEndUtc = DateTimeOffset.UtcNow,
                RawXml = "<feedback/>",
                ReceivedUtc = DateTimeOffset.UtcNow
            };
            report.Records.Add(new ReportRecord
            {
                SourceIp = "198.51.100.7",
                MessageCount = 10,
                Disposition = DispositionResult.None,
                SpfResult = AuthResult.Pass,
                DkimResult = AuthResult.Pass,
                HeaderFrom = "contoso.io"
            });

            context.Domains.Add(domain);
            context.Reports.Add(report);
            context.SaveChanges();
        }

        using (var verifyContext = CreateContext())
        {
            var savedDomain = verifyContext.Domains
                .Include(d => d.Reports)
                .ThenInclude(r => r.Records)
                .Single();

            Assert.Equal("contoso.io", savedDomain.Name);
            Assert.True(savedDomain.IsMonitored);
            Assert.Single(savedDomain.Reports);
            Assert.Single(savedDomain.Reports[0].Records);
            Assert.Equal(AuthResult.Pass, savedDomain.Reports[0].Records[0].SpfResult);
            Assert.Equal(DispositionResult.None, savedDomain.Reports[0].Records[0].Disposition);
        }
    }

    [Fact]
    public void DomainName_MustBeUnique()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        context.SaveChanges();

        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });

        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void Report_DomainReportingOrgReportId_MustBeUnique()
    {
        // Backs PollingService's idempotency fix: without this constraint, reprocessing a message
        // whose report was already stored (e.g. because MarkAsReadAsync failed after the report
        // was saved) would silently double-count volume instead of being caught.
        using var context = CreateContext();
        var domain = new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow };
        context.Domains.Add(domain);
        context.Reports.Add(new Report
        {
            Domain = domain,
            ReportingOrg = "google.com",
            ReportId = "dup-1",
            DateRangeBeginUtc = DateTimeOffset.UtcNow.AddDays(-1),
            DateRangeEndUtc = DateTimeOffset.UtcNow,
            RawXml = "<feedback/>",
            ReceivedUtc = DateTimeOffset.UtcNow
        });
        context.SaveChanges();

        context.Reports.Add(new Report
        {
            Domain = domain,
            ReportingOrg = "google.com",
            ReportId = "dup-1",
            DateRangeBeginUtc = DateTimeOffset.UtcNow.AddDays(-1),
            DateRangeEndUtc = DateTimeOffset.UtcNow,
            RawXml = "<feedback/>",
            ReceivedUtc = DateTimeOffset.UtcNow
        });

        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void ParseFailure_GraphMessageId_MustBeUnique()
    {
        using var context = CreateContext();
        context.ParseFailures.Add(new ParseFailure { GraphMessageId = "msg-1", Reason = "bad xml", AttemptCount = 1, LastAttemptedUtc = DateTimeOffset.UtcNow });
        context.SaveChanges();

        context.ParseFailures.Add(new ParseFailure { GraphMessageId = "msg-1", Reason = "bad xml again", AttemptCount = 1, LastAttemptedUtc = DateTimeOffset.UtcNow });

        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void ChangeTrackerClear_RemovesEntitiesLeftDanglingByAFailedSaveChanges()
    {
        // Regression coverage for the review finding: PollingService shares one DbContext across
        // a whole poll cycle. If a mid-cycle SaveChangesAsync throws (e.g. a constraint
        // violation), the half-built entities from that failed call stay tracked as Added unless
        // the tracker is explicitly cleared - otherwise the *next* SaveChanges call (recording a
        // ParseFailure) re-attempts them too and can throw again, uncaught. This confirms the
        // assumption PollingService's fix relies on: ChangeTracker.Clear() actually drops the
        // dangling entities, and a subsequent unrelated save then succeeds.
        using var context = CreateContext();
        context.ParseFailures.Add(new ParseFailure { GraphMessageId = "dangling", Reason = "first", AttemptCount = 1, LastAttemptedUtc = DateTimeOffset.UtcNow });
        context.ParseFailures.Add(new ParseFailure { GraphMessageId = "dangling", Reason = "second", AttemptCount = 1, LastAttemptedUtc = DateTimeOffset.UtcNow });

        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
        Assert.NotEmpty(context.ChangeTracker.Entries());

        context.ChangeTracker.Clear();
        Assert.Empty(context.ChangeTracker.Entries());

        // A subsequent, unrelated save now succeeds instead of re-attempting the dangling inserts.
        context.ParseFailures.Add(new ParseFailure { GraphMessageId = "unrelated", Reason = "ok", AttemptCount = 1, LastAttemptedUtc = DateTimeOffset.UtcNow });
        context.SaveChanges();

        Assert.Equal(0, context.ParseFailures.Count(f => f.GraphMessageId == "dangling"));
        Assert.Equal(1, context.ParseFailures.Count(f => f.GraphMessageId == "unrelated"));
    }

    [Fact]
    public void CanInsertAndQuery_PollCycle()
    {
        using (var context = CreateContext())
        {
            context.PollCycles.Add(new PollCycle
            {
                PolledUtc = DateTimeOffset.UtcNow,
                MessagesChecked = 4,
                ReportsParsed = 3,
                ParseFailures = 1,
                Succeeded = true
            });
            context.SaveChanges();
        }

        using (var verify = CreateContext())
        {
            var pollCycle = verify.PollCycles.Single();
            Assert.Equal(4, pollCycle.MessagesChecked);
            Assert.Equal(3, pollCycle.ReportsParsed);
            Assert.Equal(1, pollCycle.ParseFailures);
            Assert.True(pollCycle.Succeeded);
            Assert.Null(pollCycle.ErrorMessage);
        }
    }

    [Fact]
    public void PollCycleDailySummary_DateMustBeUnique()
    {
        using var context = CreateContext();
        context.PollCycleDailySummaries.Add(new PollCycleDailySummary { Date = new DateOnly(2026, 8, 1) });
        context.SaveChanges();

        context.PollCycleDailySummaries.Add(new PollCycleDailySummary { Date = new DateOnly(2026, 8, 1) });

        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void CanInsertAndQuery_DomainWithDmarcCheckFields()
    {
        using (var context = CreateContext())
        {
            context.Domains.Add(new Domain
            {
                Name = "contoso.io",
                FirstSeenUtc = DateTimeOffset.UtcNow,
                DmarcCheckStatus = DmarcCheckStatus.MissingAuthorizationRecord,
                DmarcCheckedUtc = DateTimeOffset.UtcNow,
                DmarcCheckDetail = "No TXT record found at contoso.io._report._dmarc.mjco.uk"
            });
            context.SaveChanges();
        }

        using (var verify = CreateContext())
        {
            var domain = verify.Domains.Single();
            Assert.Equal(DmarcCheckStatus.MissingAuthorizationRecord, domain.DmarcCheckStatus);
            Assert.NotNull(domain.DmarcCheckedUtc);
            Assert.Equal("No TXT record found at contoso.io._report._dmarc.mjco.uk", domain.DmarcCheckDetail);
        }
    }

    [Fact]
    public void Domain_DmarcCheckStatus_DefaultsToNotChecked()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        context.SaveChanges();

        using var verify = CreateContext();
        var domain = verify.Domains.Single();
        Assert.Equal(DmarcCheckStatus.NotChecked, domain.DmarcCheckStatus);
        Assert.Null(domain.DmarcCheckedUtc);
        Assert.Null(domain.DmarcCheckDetail);
    }

    [Fact]
    public void Domain_DnsProvider_DefaultsToNotChecked()
    {
        using var context = CreateContext();
        context.Domains.Add(new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow });
        context.SaveChanges();

        using var verify = CreateContext();
        var domain = verify.Domains.Single();
        Assert.Equal(DetectedDnsProvider.NotChecked, domain.DnsProvider);
        Assert.Null(domain.DnsZone);
        Assert.Null(domain.DnsProviderCheckedUtc);
    }

    [Fact]
    public void CanInsertAndQuery_ProcessedMessage()
    {
        using (var context = CreateContext())
        {
            context.ProcessedMessages.Add(new ProcessedMessage { GraphMessageId = "msg-1", ProcessedUtc = DateTimeOffset.UtcNow });
            context.SaveChanges();
        }

        using var verify = CreateContext();
        var processed = verify.ProcessedMessages.Single();
        Assert.Equal("msg-1", processed.GraphMessageId);
    }

    [Fact]
    public void ProcessedMessage_GraphMessageId_MustBeUnique()
    {
        using var context = CreateContext();
        context.ProcessedMessages.Add(new ProcessedMessage { GraphMessageId = "msg-1", ProcessedUtc = DateTimeOffset.UtcNow });
        context.SaveChanges();

        context.ProcessedMessages.Add(new ProcessedMessage { GraphMessageId = "msg-1", ProcessedUtc = DateTimeOffset.UtcNow });
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void CanInsertAndQuery_GroupWithMemberDomain()
    {
        using (var context = CreateContext())
        {
            var domain = new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow };
            var group = new Group { Name = "Client A" };
            group.Domains.Add(domain);
            context.Groups.Add(group);
            context.SaveChanges();
        }

        using var verify = CreateContext();
        var savedGroup = verify.Groups.Include(g => g.Domains).Single();
        Assert.Equal("Client A", savedGroup.Name);
        Assert.Single(savedGroup.Domains);
        Assert.Equal("contoso.io", savedGroup.Domains[0].Name);
    }

    [Fact]
    public void Group_Name_MustBeUnique()
    {
        using var context = CreateContext();
        context.Groups.Add(new Group { Name = "Client A" });
        context.SaveChanges();

        context.Groups.Add(new Group { Name = "Client A" });
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void CanInsertAndQuery_TagWithColorAndMemberDomain()
    {
        using (var context = CreateContext())
        {
            var domain = new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow };
            var tag = new Tag { Name = "primary", Color = Color.Info };
            tag.Domains.Add(domain);
            context.Tags.Add(tag);
            context.SaveChanges();
        }

        using var verify = CreateContext();
        var savedTag = verify.Tags.Include(t => t.Domains).Single(t => t.Name == "primary" && t.SystemIntentProfile == null);
        Assert.Equal("primary", savedTag.Name);
        Assert.Equal(Color.Info, savedTag.Color);
        Assert.Single(savedTag.Domains);
    }

    [Fact]
    public void Tag_Name_MustBeUnique()
    {
        using var context = CreateContext();
        context.Tags.Add(new Tag { Name = "primary", Color = Color.Primary });
        context.SaveChanges();

        context.Tags.Add(new Tag { Name = "primary", Color = Color.Secondary });
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void Domain_CanBelongToMultipleGroupsAndTags()
    {
        using (var context = CreateContext())
        {
            var domain = new Domain { Name = "contoso.io", FirstSeenUtc = DateTimeOffset.UtcNow };
            domain.Groups.Add(new Group { Name = "Client A" });
            domain.Groups.Add(new Group { Name = "Project X" });
            domain.Tags.Add(new Tag { Name = "primary", Color = Color.Primary });
            domain.Tags.Add(new Tag { Name = "secondary", Color = Color.Secondary });
            context.Domains.Add(domain);
            context.SaveChanges();
        }

        using var verify = CreateContext();
        var savedDomain = verify.Domains.Include(d => d.Groups).Include(d => d.Tags).Single();
        Assert.Equal(2, savedDomain.Groups.Count);
        Assert.Equal(2, savedDomain.Tags.Count);
    }

    [Fact]
    public void CanInsertAndQuery_RoleWithPermissions()
    {
        using (var context = CreateContext())
        {
            context.Roles.Add(new Role
            {
                Name = "Domain Manager",
                IsLocked = false,
                IsScopable = false,
                Permissions = [Permission.DomainsView, Permission.DomainsAdd, Permission.DomainsEdit]
            });
            context.SaveChanges();
        }

        using var verify = CreateContext();
        var role = verify.Roles.Single();
        Assert.Equal("Domain Manager", role.Name);
        Assert.Equal(3, role.Permissions.Count);
        Assert.Contains(Permission.DomainsAdd, role.Permissions);
    }

    [Fact]
    public void Role_Name_MustBeUnique()
    {
        using var context = CreateContext();
        context.Roles.Add(new Role { Name = "Viewer", IsLocked = false, IsScopable = true, Permissions = [Permission.DomainsView] });
        context.SaveChanges();

        context.Roles.Add(new Role { Name = "Viewer", IsLocked = false, IsScopable = true, Permissions = [Permission.DomainsView] });
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }

    [Fact]
    public void CanInsertAndQuery_UserAccessWithScopedGroups()
    {
        using (var context = CreateContext())
        {
            var role = new Role { Name = "Viewer", IsLocked = false, IsScopable = true, Permissions = [Permission.DomainsView] };
            var group = new Group { Name = "Client A" };
            context.Roles.Add(role);
            context.Groups.Add(group);
            context.SaveChanges();

            context.UserAccesses.Add(new UserAccess
            {
                Email = "client@example.com",
                RoleId = role.Id,
                ScopedGroups = [group]
            });
            context.SaveChanges();
        }

        using var verify = CreateContext();
        var access = verify.UserAccesses.Include(u => u.Role).Include(u => u.ScopedGroups).Single();
        Assert.Equal("client@example.com", access.Email);
        Assert.Null(access.EntraObjectId);
        Assert.Equal("Viewer", access.Role.Name);
        Assert.Single(access.ScopedGroups);
    }

    [Fact]
    public void UserAccess_Email_MustBeUnique()
    {
        using var context = CreateContext();
        var role = new Role { Name = "Viewer", IsLocked = false, IsScopable = true, Permissions = [Permission.DomainsView] };
        context.Roles.Add(role);
        context.SaveChanges();

        context.UserAccesses.Add(new UserAccess { Email = "person@example.com", RoleId = role.Id });
        context.SaveChanges();

        context.UserAccesses.Add(new UserAccess { Email = "person@example.com", RoleId = role.Id });
        Assert.Throws<DbUpdateException>(() => context.SaveChanges());
    }
}
