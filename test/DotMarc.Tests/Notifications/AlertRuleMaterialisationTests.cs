using System.Text.Json;
using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace DotMarc.Tests.Notifications;

[Collection("Postgres")]
public sealed class AlertRuleMaterialisationTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public AlertRuleMaterialisationTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync() => (_connectionString, _cleanup) = await _fixture.CreateDatabaseAsync();

    public async Task DisposeAsync()
    {
        if (_cleanup is not null)
            await _cleanup.DisposeAsync();
    }

    private DotMarcDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(_connectionString).Options);

    private static Dictionary<string, string> Parameters(AlertRule rule) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(rule.ParametersJson!)!;

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task PreRuleUpgrade_MaterialisesSettingsAndDestinationsBeforeDroppingColumns(int missingDays)
    {
        await using var context = CreateContext();
        await context.GetService<IMigrator>().MigrateAsync("20261118155251_AddSenderAlertSettings");
        await context.Database.ExecuteSqlRawAsync("""
            UPDATE "NotificationSettings" SET
                "MissingReportThresholdDays" = {0}, "SuspiciousRejectMinVolume" = 33,
                "SuspiciousRejectNonBenignPercent" = 70, "SpfAlertMode" = 'WheneverItFails',
                "DmarcAlertMode" = 'WheneverItFails', "DmarcAuthorizationAlertMode" = 'Off',
                "TlsrptAlertMode" = 'WheneverItFails', "MxAlertMode" = 'Off',
                "DkimAlertMode" = 'Off', "MtaStsAlertMode" = 'WheneverItFails',
                "DmarcPolicyWeakenedEnabled" = false,
                "NameserversChangedEnabled" = true, "AcknowledgeableAutoCloseDays" = 9,
                "NewSenderAlertEnabled" = false, "NewSenderDays" = 3, "NewSenderMinVolume" = 44,
                "UnauthorisedDeliveredAlertEnabled" = false, "UnauthorisedDeliveredMinVolume" = 55,
                "TeamsEnabled" = true, "TeamsWebhookUrl" = 'https://example.test/teams',
                "SlackEnabled" = false, "SlackWebhookUrl" = 'https://example.test/slack',
                "GenericWebhookEnabled" = true, "GenericWebhookUrl" = 'https://example.test/generic',
                "Enabled" = false, "CooldownMinutes" = 45, "MonitorIntervalSeconds" = 120
            WHERE "Id" = 1;
            INSERT INTO "AlertEvents" ("DomainName", "AlertType", "Severity", "Title", "Message", "IsResolved", "CreatedUtc")
            VALUES ('legacy.example', 'MissedReport', 'Warning', 'Old alert', 'm', false, CURRENT_TIMESTAMP);
            INSERT INTO "AlertTicketRules" ("AlertType", "CreateTicket", "GroupId")
            VALUES ('MissedReport', false, NULL);
            """, missingDays);
        await context.Database.MigrateAsync();
        context.ChangeTracker.Clear();

        var rules = await context.AlertRules.AsNoTracking().ToDictionaryAsync(rule => rule.Kind);
        Assert.Equal(AlertRuleKinds.All.Count, rules.Count);
        Assert.Equal(missingDays.ToString(), Parameters(rules[AlertTypes.MissedReport])[AlertRuleParameterKeys.MissingDays]);
        Assert.Equal(("33", "70"), (Parameters(rules[AlertTypes.SuspiciousRejectActivity])[AlertRuleParameterKeys.MinimumMessages],
            Parameters(rules[AlertTypes.SuspiciousRejectActivity])[AlertRuleParameterKeys.NonBenignPercent]));
        Assert.Equal(("WheneverItFails", true), (Parameters(rules[AlertTypes.SpfRecordBroken])[AlertRuleParameterKeys.Mode], rules[AlertTypes.SpfRecordBroken].Enabled));
        Assert.Equal(("WhenItBreaks", false), (Parameters(rules[AlertTypes.MxRecordBroken])[AlertRuleParameterKeys.Mode], rules[AlertTypes.MxRecordBroken].Enabled));
        foreach (var kind in new[] { AlertTypes.DmarcRecordBroken, AlertTypes.TlsrptRecordBroken, AlertTypes.MtaStsFailing })
            Assert.Equal(("WheneverItFails", true), (Parameters(rules[kind])[AlertRuleParameterKeys.Mode], rules[kind].Enabled));
        foreach (var kind in new[] { AlertTypes.DmarcAuthorizationBroken, AlertTypes.DkimRecordBroken })
            Assert.Equal(("WhenItBreaks", false), (Parameters(rules[kind])[AlertRuleParameterKeys.Mode], rules[kind].Enabled));
        Assert.Equal((false, 9), (rules[AlertTypes.DmarcPolicyWeakened].Enabled, rules[AlertTypes.DmarcPolicyWeakened].AutoCloseDays));
        Assert.Equal((true, 9), (rules[AlertTypes.NameserversChanged].Enabled, rules[AlertTypes.NameserversChanged].AutoCloseDays));
        Assert.Equal(("3", "44", false), (Parameters(rules[AlertTypes.NewUnreviewedSender])[AlertRuleParameterKeys.NewDays],
            Parameters(rules[AlertTypes.NewUnreviewedSender])[AlertRuleParameterKeys.MinimumMessages], rules[AlertTypes.NewUnreviewedSender].Enabled));
        Assert.Equal(("55", false), (Parameters(rules[AlertTypes.UnauthorisedSenderDelivered])[AlertRuleParameterKeys.MinimumMessages],
            rules[AlertTypes.UnauthorisedSenderDelivered].Enabled));
        var settings = await context.NotificationSettings.SingleAsync();
        Assert.Equal((false, 45, 120), (settings.Enabled, settings.CooldownMinutes, settings.MonitorIntervalSeconds));
        var destinations = await context.AlertDestinations.OrderBy(destination => destination.Name).ToListAsync();
        Assert.Collection(destinations,
            generic => Assert.Equal(("Generic webhook", "https://example.test/generic", true), (generic.Name, generic.Url, generic.Enabled)),
            slack => Assert.Equal(("Slack", "https://example.test/slack", false), (slack.Name, slack.Url, slack.Enabled)),
            teams => Assert.Equal(("Teams", "https://example.test/teams", true), (teams.Name, teams.Url, teams.Enabled)));
        Assert.Equal(rules[AlertTypes.MissedReport].Id, (await context.AlertEvents.SingleAsync()).AlertRuleId);
        Assert.Equal(rules[AlertTypes.MissedReport].Id, (await context.AlertTicketRules.SingleAsync()).AlertRuleId);
        Assert.False((await context.AlertTicketRules.SingleAsync()).CreateTicket);
        var columns = await context.Database.SqlQueryRaw<string>("""
            SELECT column_name AS "Value" FROM information_schema.columns
            WHERE table_schema = current_schema() AND table_name = 'NotificationSettings'
            """).ToListAsync();
        Assert.Equal(new[] { "CooldownMinutes", "Enabled", "Id", "MonitorIntervalSeconds", "TimeZoneId" }, columns.Order());
    }

    [Fact]
    public async Task PhaseOneUpgrade_MaterialisesOnlyUnmaterialisedRulesAndPreservesCustomRules()
    {
        await using var context = CreateContext();
        await context.GetService<IMigrator>().MigrateAsync("20261126115002_AddDnsPushBatchDomainReview");
        await context.Database.ExecuteSqlRawAsync("""
            UPDATE "NotificationSettings" SET "MissingReportThresholdDays" = 7, "NewSenderAlertEnabled" = false,
                "AcknowledgeableAutoCloseDays" = 4 WHERE "Id" = 1;
            INSERT INTO "AlertRules" ("Kind", "DefaultKey", "Name", "Severity", "Enabled", "Position", "StopProcessing", "ParametersJson", "AutoCloseDays")
            VALUES ('MissedReport', 'MissedReport', 'Legacy default', 'Warning', false, 0, true, NULL, NULL),
                   ('MissedReport', NULL, 'Custom', 'Warning', true, -1, true, '{{"days":"2"}}', NULL),
                   ('NewUnreviewedSender', 'NewUnreviewedSender', 'Edited', 'Warning', true, 170, true, '{{"newDays":"11"}}', NULL),
                   ('NameserversChanged', 'NameserversChanged', 'Disabled', 'Info', false, 130, true, NULL, 8);
            INSERT INTO "AlertEvents" ("DomainName", "AlertType", "Severity", "Title", "Message", "IsResolved", "CreatedUtc", "NotifiedUtc")
            VALUES ('legacy.example', 'MissedReport', 'Warning', 'Old alert', 'm', false, CURRENT_TIMESTAMP, CURRENT_TIMESTAMP);
            """);
        await context.Database.MigrateAsync();
        context.ChangeTracker.Clear();
        await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);
        var rules = await context.AlertRules.AsNoTracking().ToListAsync();
        Assert.Equal("2", Parameters(rules.Single(rule => rule.Name == "Custom"))["days"]);
        var missed = rules.Single(rule => rule.DefaultKey == AlertTypes.MissedReport);
        Assert.Equal("7", Parameters(missed)["days"]);
        Assert.False(missed.Enabled);
        var edited = rules.Single(rule => rule.DefaultKey == AlertTypes.NewUnreviewedSender);
        Assert.True(edited.Enabled);
        Assert.Equal("11", Parameters(edited)["newDays"]);
        var nameservers = rules.Single(rule => rule.DefaultKey == AlertTypes.NameserversChanged);
        Assert.False(nameservers.Enabled);
        Assert.Equal(8, nameservers.AutoCloseDays);
        var oldAlert = await context.AlertEvents.Include(alert => alert.TicketDelivery).SingleAsync();
        Assert.Equal(missed.Id, oldAlert.AlertRuleId);
        Assert.Null(oldAlert.TicketDelivery);
    }

    [Fact]
    public async Task FreshInstall_DefaultRulesMatchCurrentDefinitions()
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        await AlertRuleSeeder.EnsureDefaultPackAsync(context, CancellationToken.None);
        var rules = await context.AlertRules.AsNoTracking().ToDictionaryAsync(rule => rule.Kind);
        foreach (var expected in AlertRuleSeeder.DefaultPack())
        {
            var actual = rules[expected.Kind];
            Assert.Equal((expected.Name, expected.Severity, expected.Enabled, expected.Position, expected.AutoCloseDays),
                (actual.Name, actual.Severity, actual.Enabled, actual.Position, actual.AutoCloseDays));
            Assert.Equal(Parameters(expected), Parameters(actual));
        }
    }

    [Fact]
    public async Task InvalidLegacyMode_FailsWithoutDroppingSettings()
    {
        await using var context = CreateContext();
        await context.GetService<IMigrator>().MigrateAsync("20261204094548_AddScheduledTicketDelivery");
        await context.Database.ExecuteSqlRawAsync("""UPDATE "NotificationSettings" SET "SpfAlertMode" = 'invalid' WHERE "Id" = 1""");
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => context.Database.MigrateAsync());
        Assert.Contains("old DNS alert mode is invalid", error.Message);
        Assert.Equal("invalid", await context.Database.SqlQueryRaw<string>("""SELECT "SpfAlertMode" AS "Value" FROM "NotificationSettings" WHERE "Id" = 1""").SingleAsync());
    }

    [Fact]
    public async Task InvalidDefaultKey_FailsRatherThanApplyingAnotherKindsSettings()
    {
        await using var context = CreateContext();
        await context.GetService<IMigrator>().MigrateAsync("20261204094548_AddScheduledTicketDelivery");
        await context.Database.ExecuteSqlRawAsync("""
            INSERT INTO "AlertRules" ("Kind", "DefaultKey", "Name", "Severity", "Enabled", "Position", "StopProcessing")
            VALUES ('SpfRecordBroken', 'MissedReport', 'Invalid', 'Warning', true, 0, true)
            """);
        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => context.Database.MigrateAsync());
        Assert.Contains("default rule does not match its kind", error.Message);
        Assert.Equal(1, await context.Database.SqlQueryRaw<int>("""SELECT count(*)::int AS "Value" FROM "AlertRules" WHERE "Name" = 'Invalid'""").SingleAsync());
    }

    [Theory]
    [InlineData("20261204094548_AddScheduledTicketDelivery")]
    [InlineData("20261204214721_AssignDomainBaselineDefinitions")]
    [InlineData("20261204224424_AddDnsCheckFailureTimes")]
    [InlineData("20261205151939_AddBaselineRecommendationReview")]
    [InlineData("20261205213050_AddDmarcRecordIntent")]
    [InlineData("20261209093514_AddAlertRuleMinimumDomainAge")]
    public async Task Downgrade_RequiresRestoringABackup(string target)
    {
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
        var failedUtc = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        context.Domains.Add(new Domain
        {
            Name = "rollback.example",
            DmarcCheckFailedUtc = failedUtc,
            SpfCheckFailedUtc = failedUtc,
            MxCheckFailedUtc = failedUtc,
            DkimCheckFailedUtc = failedUtc,
            DmarcAuthorizationCheckFailedUtc = failedUtc,
            MtaStsCheckFailedUtc = failedUtc,
            TlsrptCheckFailedUtc = failedUtc
        });
        context.AlertRules.Add(new AlertRule
        {
            Kind = AlertTypes.MissedReport, Name = "Age-limited rule", Severity = "Warning", MinimumDomainAgeDays = 30, ShowOnDashboard = true
        });
        await context.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            context.GetService<IMigrator>().MigrateAsync(target));
        Assert.Contains("restore a pre-upgrade backup", error.Message);
        Assert.Empty(await context.Database.GetPendingMigrationsAsync());
        context.ChangeTracker.Clear();
        var ageRule = await context.AlertRules.SingleAsync(rule => rule.Name == "Age-limited rule");
        Assert.Equal(30, ageRule.MinimumDomainAgeDays);
        Assert.True(ageRule.ShowOnDashboard);
        var domain = await context.Domains.SingleAsync(item => item.Name == "rollback.example");
        Assert.Equal(failedUtc, domain.DmarcCheckFailedUtc);
        Assert.Equal(failedUtc, domain.SpfCheckFailedUtc);
        Assert.Equal(failedUtc, domain.MxCheckFailedUtc);
        Assert.Equal(failedUtc, domain.DkimCheckFailedUtc);
        Assert.Equal(failedUtc, domain.DmarcAuthorizationCheckFailedUtc);
        Assert.Equal(failedUtc, domain.MtaStsCheckFailedUtc);
        Assert.Equal(failedUtc, domain.TlsrptCheckFailedUtc);
    }
}
