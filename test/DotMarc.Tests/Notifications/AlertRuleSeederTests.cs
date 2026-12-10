using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Psa;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotMarc.Tests.Notifications;

[Collection("Postgres")]
public sealed class AlertRuleSeederTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public AlertRuleSeederTests(PostgresContainerFixture fixture) => _fixture = fixture;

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

    [Fact]
    public async Task Seeding_CreatesOneDefaultRulePerKind_WithTheKindsNameAndSeverity()
    {
        await using var context = CreateContext();

        await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);

        var rules = await context.AlertRules.AsNoTracking().OrderBy(rule => rule.Position).ToListAsync();
        Assert.Equal(AlertRuleKinds.All.Select(kind => kind.Key), rules.Select(rule => rule.Kind));
        Assert.All(rules, rule =>
        {
            var kind = AlertRuleKinds.Find(rule.Kind)!;
            Assert.Equal(rule.Kind, rule.DefaultKey);
            Assert.Equal(kind.DisplayName, rule.Name);
            Assert.Equal(kind.DefaultSeverity, rule.Severity);
            Assert.Equal(kind.EnabledByDefault, rule.Enabled);
            Assert.True(rule.StopProcessing);
            Assert.NotNull(rule.ParametersJson);
        });
    }

    [Fact]
    public async Task Upgrade_PreservesAlertRulesAndPerPsaTicketPolicy()
    {
        var (connectionString, cleanup) = await _fixture.CreateDatabaseAsync();
        await using var testDatabase = cleanup;
        int customRuleId;
        int haloGroupId;
        await using (var before = new DotMarcDbContext(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connectionString).Options))
        {
            await before.GetService<IMigrator>().MigrateAsync("20261204094548_AddScheduledTicketDelivery");
            foreach (var rule in AlertRuleSeeder.DefaultPack())
            {
                await before.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "AlertRules" ("Kind", "Name", "Severity", "Enabled", "Position", "StopProcessing", "DefaultKey", "ParametersJson")
                    VALUES ({rule.Kind}, {rule.Name}, {rule.Severity}, {rule.Enabled}, {rule.Position}, {rule.StopProcessing}, {rule.DefaultKey}, {rule.ParametersJson})
                    """);
            }
            await before.Database.ExecuteSqlRawAsync("""
                INSERT INTO "Groups" ("Name") VALUES ('Halo group'), ('ConnectWise group');
                INSERT INTO "Domains" (
                    "Name", "IsMonitored", "SortOrder", "FirstSeenUtc", "DmarcCheckStatus", "DkimCheckStatus", "DkimSelectors",
                    "DmarcAuthorizationCheckStatus", "DnsProvider", "DnsNameservers", "MtaStsEnabled", "MtaStsMaxAgeSeconds",
                    "MtaStsMode", "MtaStsMxHosts", "MtaStsStatus", "MxCheckStatus", "SpfCheckStatus", "TlsrptCheckStatus")
                SELECT name, false, 0, CURRENT_TIMESTAMP, 'NotChecked', 'NotConfigured', ARRAY[]::text[],
                    'NotChecked', 'Unknown', ARRAY[]::text[], false, 604800, 'Testing', ARRAY[]::text[],
                    'NotConfigured', 'NotChecked', 'NotChecked', 'NotChecked'
                FROM (VALUES ('multi.example'), ('direct.example'), ('ungrouped.example')) AS domains(name);
                INSERT INTO "DomainGroup" ("DomainsId", "GroupsId")
                SELECT d."Id", g."Id" FROM "Domains" d CROSS JOIN "Groups" g
                WHERE (d."Name" = 'multi.example' AND g."Name" IN ('Halo group', 'ConnectWise group'))
                   OR (d."Name" = 'direct.example' AND g."Name" = 'ConnectWise group');
                INSERT INTO "PsaCompanyLinks" ("Psa", "GroupId", "CompanyId", "CompanyName")
                SELECT 'HaloPsa', "Id", '7', 'Company 7' FROM "Groups" WHERE "Name" = 'Halo group'
                UNION ALL SELECT 'ConnectWise', "Id", '250', 'Company 250' FROM "Groups" WHERE "Name" = 'ConnectWise group';
                INSERT INTO "PsaCompanyLinks" ("Psa", "DomainId", "CompanyId", "CompanyName")
                SELECT 'HaloPsa', "Id", '99', 'Company 99' FROM "Domains" WHERE "Name" = 'direct.example'
                UNION ALL SELECT 'HaloPsa', "Id", '100', 'Company 100' FROM "Domains" WHERE "Name" = 'ungrouped.example';
                """);
            haloGroupId = await before.Database.SqlQueryRaw<int>("""SELECT "Id" AS "Value" FROM "Groups" WHERE "Name" = 'Halo group'""").SingleAsync();
            var cwGroupId = await before.Database.SqlQueryRaw<int>("""SELECT "Id" AS "Value" FROM "Groups" WHERE "Name" = 'ConnectWise group'""").SingleAsync();

            await before.Database.ExecuteSqlRawAsync("""
                INSERT INTO "AlertRules" ("Kind", "Name", "Severity", "Enabled", "Position", "StopProcessing",
                    "CooldownMinutes", "ParametersJson", "QuietMode", "QuietStartMinutes", "QuietEndMinutes", "EscalateAfterMinutes")
                VALUES ('MissedReport', 'Custom missing report', 'Critical', true, -10, true, 45, '{{"days":"5"}}', 'Hold', 60, 120, 90);
                UPDATE "AlertRules" SET "TicketMode" = 'Always' WHERE "DefaultKey" = 'MissedReport';
                UPDATE "AlertRules" SET "Enabled" = true, "TicketMode" = 'Never' WHERE "DefaultKey" = 'NameserversChanged';
                """);
            customRuleId = await before.Database.SqlQueryRaw<int>("""SELECT "Id" AS "Value" FROM "AlertRules" WHERE "Name" = 'Custom missing report'""").SingleAsync();
            await before.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "AlertRuleScopeEntries" ("AlertRuleId", "Target", "TargetId", "Exclude")
                VALUES ({customRuleId}, 'Group', {haloGroupId}, false)
                """);
            before.AlertTicketRules.AddRange(
                new AlertTicketRule { AlertType = AlertTypes.MissedReport, CreateTicket = false },
                new AlertTicketRule { AlertType = AlertTypes.MissedReport, GroupId = haloGroupId, CreateTicket = false },
                new AlertTicketRule { AlertType = AlertTypes.MissedReport, GroupId = cwGroupId, CreateTicket = true },
                new AlertTicketRule { AlertType = AlertTypes.SpfRecordBroken, CreateTicket = false },
                new AlertTicketRule { AlertType = AlertTypes.SpfRecordBroken, GroupId = cwGroupId, CreateTicket = true },
                new AlertTicketRule { AlertType = AlertTypes.NameserversChanged, CreateTicket = true },
                new AlertTicketRule { AlertType = "RetiredType", CreateTicket = false });
            await before.SaveChangesAsync();
            var existing = NewAlert("historic.example", AlertTypes.MissedReport, resolved: false, ruleId: customRuleId);
            before.AlertEvents.Add(existing);
            await before.SaveChangesAsync();
            before.AlertTickets.Add(new AlertTicket { AlertEventId = existing.Id, Psa = PsaKind.HaloPsa, TicketId = "existing", IsOpen = true });
            await before.SaveChangesAsync();

        }

        await using var context = new DotMarcDbContext(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connectionString).Options);
        await context.Database.MigrateAsync();
        var rules = await AlertRuleSet.LoadAsync(context, CancellationToken.None);
        await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);

        var custom = await context.AlertRules.Include(rule => rule.Scope).SingleAsync(rule => rule.Id == customRuleId);
        Assert.Equal("Custom missing report", custom.Name);
        Assert.Equal("Critical", custom.Severity);
        Assert.Equal(-10, custom.Position);
        Assert.True(custom.StopProcessing);
        Assert.Equal(45, custom.CooldownMinutes);
        Assert.Null(custom.MinimumDomainAgeDays);
        Assert.Equal("""{"days":"5"}""", custom.ParametersJson);
        Assert.Equal(AlertQuietMode.Hold, custom.QuietMode);
        Assert.Equal(60, custom.QuietStartMinutes);
        Assert.Equal(120, custom.QuietEndMinutes);
        Assert.Equal(90, custom.EscalateAfterMinutes);
        Assert.Equal(haloGroupId, Assert.Single(custom.Scope).TargetId);
        Assert.Equal(AlertTicketMode.FollowRules, custom.TicketMode);
        Assert.Equal(AlertTicketPsaMode.All, custom.TicketPsaMode);
        Assert.Equal(AlertRuleKinds.All.Count + 1, await context.AlertRules.CountAsync());
        Assert.Equal(7, await context.AlertTicketRules.CountAsync());
        var defaultsByKind = await context.AlertRules.Where(rule => rule.DefaultKey != null)
            .ToDictionaryAsync(rule => rule.DefaultKey!, rule => rule.Id);
        var ticketRules = await context.AlertTicketRules.AsNoTracking().ToListAsync();
        Assert.All(ticketRules.Where(rule => rule.AlertType != "RetiredType"),
            rule => Assert.Equal(defaultsByKind[rule.AlertType], rule.AlertRuleId));
        Assert.Null(ticketRules.Single(rule => rule.AlertType == "RetiredType").AlertRuleId);
        var existingAlert = await context.AlertEvents.SingleAsync();
        Assert.Equal(customRuleId, existingAlert.AlertRuleId);
        Assert.True((await context.AlertTickets.SingleAsync()).IsOpen);
        Assert.Equal("existing", (await context.AlertTickets.SingleAsync()).TicketId);

        var halo = new FakePsaProvider(PsaKind.HaloPsa);
        var connectWise = new FakePsaProvider(PsaKind.ConnectWise);
        var service = new PsaTicketService([halo, connectWise], NullLogger<PsaTicketService>.Instance);
        foreach (var (name, kind, expectedRuleId) in new[]
        {
            ("multi.example", AlertTypes.MissedReport, customRuleId),
            ("direct.example", AlertTypes.SpfRecordBroken, 0),
            ("ungrouped.example", AlertTypes.MissedReport, 0),
            ("ungrouped.example", AlertTypes.NameserversChanged, 0)
        })
        {
            var domain = await PsaCompanyResolver.IncludeLinks(context.Domains).AsNoTracking().SingleAsync(candidate => candidate.Name == name);
            var facts = new DomainFacts(domain.Id, domain.Groups.Select(group => group.Id).ToHashSet(), new HashSet<int>());
            var rule = Assert.Single(rules.For(kind, facts)).Rule;
            if (expectedRuleId != 0)
            {
                Assert.Equal(expectedRuleId, rule.Id);
            }
            else
            {
                Assert.Equal(kind, rule.DefaultKey);
            }

            await service.CreateTicketsAsync(context, NewAlert(name, kind, resolved: false, ruleId: rule.Id));
        }

        Assert.Equal(["ungrouped.example"], halo.Created.Select(request => request.DomainName));
        Assert.Equal(["multi.example", "direct.example"], connectWise.Created.Select(request => request.DomainName));

        context.ChangeTracker.Clear();
        await AlertTicketRuleService.SetGlobalAsync(context, AuditActor.ForSystem("Test"), AlertTypes.SpfRecordBroken, true);
        await AlertTicketRuleService.SetForGroupAsync(context, AuditActor.ForSystem("Test"), haloGroupId, AlertTypes.MissedReport, true);
        await using var firstSeeder = new DotMarcDbContext(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connectionString).Options);
        await using var secondSeeder = new DotMarcDbContext(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connectionString).Options);
        await Task.WhenAll(
            AlertRuleSeeder.EnsureDefaultPackAsync(firstSeeder, CancellationToken.None),
            AlertRuleSeeder.EnsureDefaultPackAsync(secondSeeder, CancellationToken.None));
        Assert.True((await AlertTicketRuleService.GetGlobalAsync(context))[AlertTypes.SpfRecordBroken]);
        Assert.True((await AlertTicketRuleService.GetForGroupAsync(context, haloGroupId))[AlertTypes.MissedReport]);
        Assert.Equal(AlertTicketMode.FollowRules, (await context.AlertRules.SingleAsync(rule => rule.DefaultKey == AlertTypes.SpfRecordBroken)).TicketMode);
        Assert.Equal(AlertRuleKinds.All.Count + 1, await context.AlertRules.CountAsync());

        var spfRule = rules.For(AlertTypes.SpfRecordBroken, DomainFacts.None).Single().Rule;
        await service.CreateTicketsAsync(context, NewAlert("direct.example", AlertTypes.SpfRecordBroken, resolved: false, ruleId: spfRule.Id));
        await service.CreateTicketsAsync(context, NewAlert("multi.example", AlertTypes.MissedReport, resolved: false, ruleId: customRuleId));
        Assert.Equal(["ungrouped.example", "direct.example", "multi.example"], halo.Created.Select(request => request.DomainName));
    }

    [Fact]
    public async Task Seeding_AttachesLegacyTicketSettingsCreatedBeforeTheDefaultPack()
    {
        await using var context = CreateContext();
        context.AlertTicketRules.Add(new AlertTicketRule { AlertType = AlertTypes.MissedReport, CreateTicket = false });
        await context.SaveChangesAsync();

        await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);
        context.ChangeTracker.Clear();

        var rule = await context.AlertRules.Include(rule => rule.SharedTicketRules)
            .SingleAsync(rule => rule.DefaultKey == AlertTypes.MissedReport);
        Assert.False(Assert.Single(rule.SharedTicketRules).CreateTicket);
    }

    [Fact]
    public async Task TicketSettings_CannotBeAttachedToAnUnrelatedRule()
    {
        await using var context = CreateContext();
        await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);
        var other = await context.AlertRules.SingleAsync(rule => rule.DefaultKey == AlertTypes.SpfRecordBroken);
        context.AlertTicketRules.Add(new AlertTicketRule
        {
            AlertType = AlertTypes.MissedReport, AlertRuleId = other.Id, CreateTicket = false
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Seeding_IsIdempotent()
    {
        await using var context = CreateContext();

        await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);
        await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);

        Assert.Equal(AlertRuleKinds.All.Count, await context.AlertRules.CountAsync());
    }

    [Fact]
    public async Task Seeding_DoesNotOverwriteAnAdminsChanges()
    {
        await using (var context = CreateContext())
        {
            await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);
            var rule = await context.AlertRules.SingleAsync(candidate => candidate.DefaultKey == AlertTypes.MissedReport);
            rule.Name = "Renamed";
            rule.Severity = "Info";
            rule.Enabled = false;
            await context.SaveChangesAsync();
        }

        await using var seedContext = CreateContext();
        await AlertRuleSeeder.EnsureDefaultPackAsync(seedContext, CancellationToken.None);

        var kept = await seedContext.AlertRules.AsNoTracking().SingleAsync(candidate => candidate.DefaultKey == AlertTypes.MissedReport);
        Assert.Equal("Renamed", kept.Name);
        Assert.Equal("Info", kept.Severity);
        Assert.False(kept.Enabled);
    }

    [Fact]
    public async Task Seeding_AddsAMissingKindOnly()
    {
        await using (var context = CreateContext())
        {
            await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);
            context.AlertRules.Remove(await context.AlertRules.SingleAsync(candidate => candidate.DefaultKey == AlertTypes.SpfRecordBroken));
            await context.SaveChangesAsync();
        }

        await using var seedContext = CreateContext();
        await AlertRuleSeeder.EnsureDefaultPackAsync(seedContext, CancellationToken.None);

        Assert.Equal(AlertRuleKinds.All.Count, await seedContext.AlertRules.CountAsync());
        Assert.Single(await seedContext.AlertRules.Where(candidate => candidate.DefaultKey == AlertTypes.SpfRecordBroken).ToListAsync());
    }

    [Fact]
    public async Task Seeding_PointsAlertsWithNoRuleAtTheirTypesDefaultRule()
    {
        int otherRuleId;
        await using (var context = CreateContext())
        {
            context.AlertRules.Remove(await context.AlertRules.SingleAsync(rule => rule.DefaultKey == AlertTypes.MissedReport));
            var otherRule = new AlertRule { Kind = AlertTypes.MissedReport, Name = "Other", Severity = "Warning" };
            context.AlertRules.Add(otherRule);
            await context.SaveChangesAsync();
            otherRuleId = otherRule.Id;
            context.AlertEvents.AddRange(
                NewAlert("a.test", AlertTypes.MissedReport, resolved: false),
                NewAlert("b.test", AlertTypes.NewUnreviewedSender, resolved: true),
                NewAlert("c.test", AlertTypes.MissedReport, resolved: false, ruleId: otherRuleId));
            await context.SaveChangesAsync();
        }

        await using (var seedContext = CreateContext())
        {
            await AlertRuleSeeder.EnsureDefaultPackAsync(seedContext, CancellationToken.None);
        }

        await using var readContext = CreateContext();
        var defaultRules = await readContext.AlertRules.AsNoTracking().Where(rule => rule.DefaultKey != null).ToDictionaryAsync(rule => rule.Kind, rule => rule.Id);
        var alerts = await readContext.AlertEvents.AsNoTracking().ToDictionaryAsync(alert => alert.DomainName);
        Assert.Equal(defaultRules[AlertTypes.MissedReport], alerts["a.test"].AlertRuleId);
        Assert.Equal(defaultRules[AlertTypes.NewUnreviewedSender], alerts["b.test"].AlertRuleId);
        Assert.Equal(otherRuleId, alerts["c.test"].AlertRuleId);
    }

    [Fact]
    public async Task TwoSeedersAtOnce_EndWithOneRulePerKind()
    {
        await using var firstContext = CreateContext();
        await using var secondContext = CreateContext();

        await Task.WhenAll(
            AlertRuleSeeder.EnsureDefaultPackAsync(firstContext, CancellationToken.None),
            AlertRuleSeeder.EnsureDefaultPackAsync(secondContext, CancellationToken.None));

        await using var readContext = CreateContext();
        Assert.Equal(AlertRuleKinds.All.Count, await readContext.AlertRules.CountAsync());
    }

    private static AlertEvent NewAlert(string domainName, string alertType, bool resolved, int? ruleId = null) => new()
    {
        DomainName = domainName, AlertType = alertType, Severity = "Warning", Title = "t", Message = "m", IsResolved = resolved, AlertRuleId = ruleId
    };
}
