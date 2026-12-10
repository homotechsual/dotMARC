using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Demo;
using DotMarc.DnsPush;
using DotMarc.Psa;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DotMarc.Tests.Demo;

[Collection("Postgres")]
public sealed class DemoDataSeederTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public DemoDataSeederTests(PostgresContainerFixture fixture) => _fixture = fixture;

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

    private static DemoDataset SampleDataset() => DemoDataGenerator.Generate(new Random(1), new DateTimeOffset(2026, 8, 28, 6, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task ResetAsync_RestoresStartingBaselinesAndRemovesVisitorDefinitions()
    {
        await using (var setup = CreateContext())
        {
            var parked = await setup.DomainBaselines.SingleAsync(baseline => baseline.SystemIntentProfile == DomainIntentProfile.Parked);
            parked.Name = "Visitor edit";
            parked.SendingProhibited = false;
            setup.DomainBaselines.Add(new DomainBaseline { Name = "Visitor baseline", ReceivingProhibited = true });
            await setup.SaveChangesAsync();
        }

        await using (var reset = CreateContext())
            await DemoDataSeeder.ResetAsync(reset, SampleDataset(), CancellationToken.None);

        await using var verify = CreateContext();
        var baselines = await verify.DomainBaselines.AsNoTracking().OrderBy(baseline => baseline.Name).ToListAsync();
        Assert.Equal(new[] { "Active", "Alias", "Parked" }, baselines.Select(baseline => baseline.Name));
        Assert.All(baselines, baseline => { Assert.True(baseline.RequireDmarcReporting); Assert.False(baseline.NeedsRecommendationReview); });
        var restored = baselines.Single(baseline => baseline.SystemIntentProfile == DomainIntentProfile.Parked);
        Assert.True(restored.SendingProhibited);
        Assert.True(restored.ReceivingProhibited);
        Assert.True(restored.RequireDmarcReporting);
        Assert.False(restored.ExpectRegularReports);
        Assert.Equal(DmarcPolicyLevel.Reject, restored.TargetDmarcPolicy);
        Assert.Null(restored.TargetDmarcSubdomainPolicy);
    }

    [Fact]
    public async Task ResetRemovesOldGroupDnsReviews()
    {
        await using (var setup = CreateContext())
        {
            setup.DnsPushBatches.Add(new DnsPushBatch
            {
                Id = Guid.NewGuid(), StartedBy = "demo", Provider = "cloudflare", Target = "dmarc",
                ScopeGroupId = 1, Status = DnsPushBatchStatus.Planned, CreatedUtc = DateTimeOffset.UtcNow,
                ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30),
                Domains = [new DnsPushBatchDomain { DomainId = 1, DomainName = "old.example" }]
            });
            await setup.SaveChangesAsync();
        }
        await using (var reset = CreateContext())
            await DemoDataSeeder.ResetAsync(reset, SampleDataset(), CancellationToken.None);
        await using var verify = CreateContext();
        Assert.Empty(await verify.DnsPushBatches.ToListAsync());
        Assert.Empty(await verify.DnsPushBatchDomains.ToListAsync());
    }

    [Fact]
    public async Task ResetAsync_WritesAllDomainsGroupsAndReports()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        Assert.Equal(25, await verify.Domains.CountAsync());
        Assert.Equal(12, await verify.Groups.CountAsync());
        Assert.True(await verify.Reports.CountAsync() > 0);
        Assert.True(await verify.ReportRecords.CountAsync() > 0);
    }

    [Fact]
    public async Task ResetAsync_SeedsAnOpenTicketForEveryPsa_EachOnADifferentOpenAlert()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        var openTickets = await verify.AlertTickets.AsNoTracking().Where(ticket => ticket.IsOpen).ToListAsync();
        Assert.Equal(Enum.GetValues<PsaKind>().Order(), openTickets.Select(ticket => ticket.Psa).Order());
        var alertIds = openTickets.Select(ticket => ticket.AlertEventId).ToList();
        var alerts = await verify.AlertEvents.AsNoTracking().Where(alert => alertIds.Contains(alert.Id)).ToListAsync();
        Assert.Equal(openTickets.Count, alerts.Count);
        Assert.All(alerts, alert => Assert.False(alert.IsResolved));
    }

    [Fact]
    public async Task ResetAsync_SeedsAClosedTicketOnAResolvedAlert_AndReseedingDoesNotDuplicateTickets()
    {
        using var context = CreateContext();
        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);
        using var secondContext = CreateContext();
        await DemoDataSeeder.ResetAsync(secondContext, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        var closed = await verify.AlertTickets.AsNoTracking().Where(ticket => !ticket.IsOpen).ToListAsync();
        var resolvedAlert = await verify.AlertEvents.AsNoTracking().SingleAsync(alert => alert.Id == closed.Single().AlertEventId);
        Assert.True(resolvedAlert.IsResolved);
        Assert.Equal(DemoTickets.Samples.Count, await verify.AlertTickets.CountAsync());
    }

    [Fact]
    public async Task ResetAsync_SeedsAdminAndViewerRolesAndGrants()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        var admin = await verify.Roles.SingleAsync(r => r.Name == "Admin");
        var viewer = await verify.Roles.SingleAsync(r => r.Name == "Viewer");

        var adminGrant = await verify.UserAccesses.SingleAsync(u => u.Email == DemoDataSeeder.AdminEmail);
        Assert.Equal(admin.Id, adminGrant.RoleId);

        var viewerGrant = await verify.UserAccesses
            .Include(u => u.ScopedGroups)
            .SingleAsync(u => u.Email == DemoDataSeeder.ViewerEmail);
        Assert.Equal(viewer.Id, viewerGrant.RoleId);
        Assert.Equal(DemoDataSeeder.ViewerScopedGroupName, Assert.Single(viewerGrant.ScopedGroups).Name);
    }

    [Fact]
    public async Task ResetAsync_GivesAuroraRetailAMonthlyReportSchedule()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        var schedule = await verify.GroupReportSchedules.SingleAsync();
        Assert.Equal(DemoDataSeeder.ViewerScopedGroupName, (await verify.Groups.SingleAsync(group => group.Id == schedule.GroupId)).Name);
        Assert.Equal(DotMarc.Reporting.ClientReports.ReportFrequency.Monthly, schedule.Frequency);
        Assert.Equal(["reports@aurora-retail.example"], schedule.Recipients);
    }

    [Fact]
    public async Task ResetAsync_PutsReportAndEmailSettingsBack()
    {
        using (var context = CreateContext())
        {
            var reports = await context.ReportSettings.SingleAsync();
            reports.TimeZoneId = "Australia/Sydney";
            reports.SendHour = 22;
            reports.NumberFormat = "de-DE";
            var email = await context.EmailSettings.SingleAsync();
            email.Provider = DotMarc.Email.EmailProvider.Smtp;
            email.FromAddress = "someone@example.com";
            email.SmtpHost = "smtp.example.com";
            await context.SaveChangesAsync();
        }

        using (var context = CreateContext())
        {
            await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);
        }

        using var verify = CreateContext();
        var resetReports = await verify.ReportSettings.SingleAsync();
        var resetEmail = await verify.EmailSettings.SingleAsync();
        Assert.Equal(("UTC", 6, "en-GB"), (resetReports.TimeZoneId, resetReports.SendHour, resetReports.NumberFormat));
        Assert.Equal((DotMarc.Email.EmailProvider.Off, (string?)null, (string?)null), (resetEmail.Provider, resetEmail.FromAddress, resetEmail.SmtpHost));
    }

    [Fact]
    public async Task ResetAsync_IsRepeatable_WithoutAccumulatingDuplicateRows()
    {
        using (var context = CreateContext())
        {
            await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);
        }

        using (var context = CreateContext())
        {
            await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);
        }

        using var verify = CreateContext();
        Assert.Equal(25, await verify.Domains.CountAsync());
        Assert.Equal(2, await verify.Roles.CountAsync());
        Assert.Equal(3, await verify.UserAccesses.CountAsync()); // Demo Admin, Demo Viewer and Demo Client
    }

    [Fact]
    public async Task ResetAsync_WritesMtaStsFieldsOntoDomains()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        var aurora = await verify.Domains.SingleAsync(d => d.Name == "aurora-retail.example");
        Assert.True(aurora.MtaStsEnabled);
        Assert.Equal(MtaStsStatus.Active, aurora.MtaStsStatus);
        Assert.Equal(MtaStsMode.Enforce, aurora.MtaStsMode);
        Assert.NotEmpty(aurora.MtaStsMxHosts);
        Assert.NotNull(aurora.MtaStsCheckedUtc);

        var driftwoodMedia = await verify.Domains.SingleAsync(d => d.Name == "driftwood-media.example");
        Assert.False(driftwoodMedia.MtaStsEnabled);
        Assert.Equal(MtaStsStatus.NotConfigured, driftwoodMedia.MtaStsStatus);
        Assert.Empty(driftwoodMedia.MtaStsMxHosts);
    }

    [Fact]
    public async Task ResetAsync_WritesTlsrptFieldsAndReportsOntoDomains()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        var cobaltFreight = await verify.Domains
            .Include(d => d.TlsrptReports).ThenInclude(r => r.Policies).ThenInclude(p => p.FailureDetails)
            .SingleAsync(d => d.Name == "cobalt-freight.example");
        Assert.Equal(TlsrptCheckStatus.Misconfigured, cobaltFreight.TlsrptCheckStatus);
        Assert.NotNull(cobaltFreight.TlsrptCheckedUtc);
        Assert.NotEmpty(cobaltFreight.TlsrptReports);
        var policy = Assert.Single(cobaltFreight.TlsrptReports.First().Policies);
        Assert.True(policy.FailedSessionCount > 0);
        Assert.NotEmpty(policy.FailureDetails);

        var brightlineLegal = await verify.Domains
            .Include(d => d.TlsrptReports)
            .SingleAsync(d => d.Name == "brightline-legal.example");
        Assert.Equal(TlsrptCheckStatus.MissingOwnRecord, brightlineLegal.TlsrptCheckStatus);
        Assert.Empty(brightlineLegal.TlsrptReports);
    }

    [Fact]
    public async Task ResetAsync_WritesAlertEvents()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        Assert.Equal(8, await verify.AlertEvents.CountAsync());

        var missedReport = await verify.AlertEvents.SingleAsync(a => a.DomainName == "fleet.cobalt-freight.example");
        Assert.Equal("MissedReport", missedReport.AlertType);
        Assert.False(missedReport.IsResolved);

        var resolvedTlsFailure = await verify.AlertEvents.SingleAsync(a => a.DomainName == "shop.aurora-retail.example" && a.AlertType == "TlsrptFailure");
        Assert.True(resolvedTlsFailure.IsResolved);
        Assert.NotNull(resolvedTlsFailure.ResolvedUtc);
    }

    [Fact]
    public async Task ResetAsync_WritesPollCyclesAndParseFailures()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        Assert.True(await verify.PollCycles.CountAsync() > 0);
        Assert.True(await verify.PollCycleDailySummaries.CountAsync() > 0);
        Assert.True(await verify.ParseFailures.CountAsync() > 0);
    }

    /// <summary>Proves ResetAsync's truncate-then-write is one atomic transaction, per the design
    /// spec's explicit requirement. Seeds a valid baseline, then feeds a dataset engineered to
    /// throw mid-WriteAsync (two domains sharing a name, violating Domain's unique index on
    /// Name) into a second ResetAsync call. If the truncate and write were not in the same
    /// transaction, the failed reset would still have committed the TRUNCATE, leaving the
    /// database empty (denying every demo visitor access until the next scheduled reset). With
    /// the fix, the whole attempt rolls back and the baseline data seeded before it is
    /// untouched.</summary>
    [Fact]
    public async Task ResetAsync_RollsBackTheTruncate_WhenWriteAsyncFailsPartway()
    {
        using (var context = CreateContext())
        {
            await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);
        }

        using (var verifyBaseline = CreateContext())
        {
            Assert.Equal(25, await verifyBaseline.Domains.CountAsync());
        }

        var validDataset = SampleDataset();
        var brokenDataset = validDataset with
        {
            Domains =
            [
                validDataset.Domains[0],
                validDataset.Domains[1] with { Name = validDataset.Domains[0].Name },
                .. validDataset.Domains.Skip(2)
            ]
        };

        using (var context = CreateContext())
        {
            await Assert.ThrowsAnyAsync<Exception>(
                () => DemoDataSeeder.ResetAsync(context, brokenDataset, CancellationToken.None));
        }

        using var verify = CreateContext();
        Assert.Equal(25, await verify.Domains.CountAsync());
        Assert.Equal(3, await verify.UserAccesses.CountAsync()); // Demo Admin, Demo Viewer and Demo Client
    }

    [Fact]
    public async Task ResetAsync_WritesTheAlertStatesAndDmarcPolicies()
    {
        using var context = CreateContext();

        await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);

        using var verify = CreateContext();
        Assert.Equal(3, await verify.DomainAlertStates.CountAsync());
        var aurora = await verify.Domains.SingleAsync(domain => domain.Name == "aurora-retail.example");
        Assert.Equal(DmarcPolicyLevel.Quarantine, aurora.DmarcPolicy);
        Assert.Single(await verify.DomainAlertStates.Where(state => state.DomainId == aurora.Id).ToListAsync());
    }

    [Fact]
    public async Task ResetAsync_SeedsADmarcTargetAtSystemAndGroupLevel_ResettingAVisitorsChange()
    {
        using (var firstContext = CreateContext())
        {
            await DemoDataSeeder.ResetAsync(firstContext, SampleDataset(), CancellationToken.None);
            (await firstContext.DnsRecordSettings.SingleAsync()).TargetDmarcPolicy = DmarcPolicyLevel.None;
            await firstContext.SaveChangesAsync();
        }

        using (var secondContext = CreateContext())
        {
            await DemoDataSeeder.ResetAsync(secondContext, SampleDataset(), CancellationToken.None);
        }

        using var verify = CreateContext();
        Assert.Equal(DmarcPolicyLevel.Quarantine, (await verify.DnsRecordSettings.SingleAsync()).TargetDmarcPolicy);
        var groupTargets = await verify.Groups.Where(group => group.TargetDmarcPolicy != null).OrderBy(group => group.Name).ToListAsync();
        Assert.Equal(
            [("Brightline Legal", DmarcPolicyLevel.Quarantine), ("Cobalt Freight", DmarcPolicyLevel.Reject)],
            groupTargets.Select(group => (group.Name, group.TargetDmarcPolicy)));
    }

    [Fact]
    public async Task ResetAsync_PutsADomainInTwoGroupsWithDifferentTargets_AndItStillMeetsTheStrictestOfThem()
    {
        using (var context = CreateContext())
        {
            await DemoDataSeeder.ResetAsync(context, SampleDataset(), CancellationToken.None);
        }

        using var verify = CreateContext();
        var settings = await verify.DnsRecordSettings.AsNoTracking().SingleAsync();
        var domain = await verify.Domains.AsNoTracking().Include(candidate => candidate.Groups).SingleAsync(candidate => candidate.Name == "brightline-legal.example");
        var effectiveTarget = DmarcTargetResolver.Resolve(domain, settings);

        Assert.Equal(["Brightline Legal", "Cobalt Freight"], domain.Groups.Select(group => group.Name).Order());
        Assert.Equal(DmarcPolicyLevel.Reject, effectiveTarget?.Policy);
        Assert.Equal(DmarcTargetOutcome.Meets, DmarcTargetCheck.Outcome(domain, effectiveTarget));
    }
}
