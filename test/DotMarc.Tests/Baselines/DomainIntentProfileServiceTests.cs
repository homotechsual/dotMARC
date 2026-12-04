using DotMarc.Audit;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace DotMarc.Tests.Baselines;

[Collection("Postgres")]
public sealed class DomainIntentProfileServiceTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public async Task InitializeAsync()
    {
        (_connectionString, _cleanup) = await fixture.CreateDatabaseAsync();
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_cleanup is not null) await _cleanup.DisposeAsync();
    }

    private DotMarcDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(_connectionString).Options);

    [Fact]
    public async Task AssignmentsAreAuditedAndDoNotChangeExistingExpectationsOrDnsObservations()
    {
        int domainId, groupId;
        await using (var db = CreateContext())
        {
            var group = new Group { Name = "Example" };
            var domain = new Domain
            {
                Name = "example.com", Groups = [group], IsMonitored = true,
                SendingProhibited = true, ReceivingProhibited = false, RequireDmarcReporting = true,
                SpfCheckStatus = SpfCheckStatus.Ok, FirstSeenUtc = DateTimeOffset.UtcNow
            };
            db.Domains.Add(domain);
            await db.SaveChangesAsync();
            (domainId, groupId) = (domain.Id, group.Id);
        }
        await using (var db = CreateContext())
        {
            Assert.True(await DomainIntentProfileService.SetGroupAsync(db, TestActors.Admin, groupId, DomainIntentProfile.Parked));
            Assert.True(await DomainIntentProfileService.SetDomainAsync(db, TestActors.Admin, domainId, DomainIntentProfile.Active, false));
            Assert.True(await DomainIntentProfileService.SetDomainAsync(db, TestActors.Admin, domainId, DomainIntentProfile.Active, false));
        }
        await using (var db = CreateContext())
        {
            var domain = await db.Domains.Include(candidate => candidate.Groups).SingleAsync();
            Assert.Equal(DomainIntentProfile.Active, DomainIntentProfileResolver.Resolve(domain).Profile);
            Assert.False(DomainIntentProfileResolver.Resolve(domain).ExpectRegularReports);
            Assert.True(domain.IsMonitored);
            Assert.True(domain.SendingProhibited);
            Assert.False(domain.ReceivingProhibited);
            Assert.True(domain.RequireDmarcReporting);
            Assert.Equal(SpfCheckStatus.Ok, domain.SpfCheckStatus);
            Assert.Equal(2, await db.AuditEntries.CountAsync(entry => entry.Action == AuditActions.DomainIntentProfileSaved));
        }
    }

    [Fact]
    public async Task MissingAssignmentsAndInvalidProfilesDoNotWrite()
    {
        await using var db = CreateContext();
        Assert.False(await DomainIntentProfileService.SetGroupAsync(db, TestActors.Admin, 999, DomainIntentProfile.Active));
        Assert.False(await DomainIntentProfileService.SetDomainAsync(db, TestActors.Admin, 999, null, null));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            DomainIntentProfileService.SetGroupAsync(db, TestActors.Admin, 999, (DomainIntentProfile)999));
        Assert.Empty(await db.AuditEntries.ToListAsync());
    }

    [Fact]
    public async Task ExistingDomainsRemainUnassignedAfterUpgrade()
    {
        var (connectionString, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var options = new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connectionString).Options;
            await using (var before = new DotMarcDbContext(options))
            {
                await before.GetService<IMigrator>().MigrateAsync("20261204111537_RetireLegacyNotificationSettings");
                await before.Database.ExecuteSqlRawAsync("""
                    INSERT INTO "Domains" (
                        "Name", "IsMonitored", "SortOrder", "FirstSeenUtc", "DmarcCheckStatus",
                        "DkimCheckStatus", "DkimSelectors", "DmarcAuthorizationCheckStatus", "DnsProvider", "DnsNameservers",
                        "MtaStsEnabled", "MtaStsMaxAgeSeconds", "MtaStsMode", "MtaStsMxHosts", "MtaStsStatus",
                        "MxCheckStatus", "SpfCheckStatus", "TlsrptCheckStatus")
                    VALUES
                        ('monitored.example', true, 0, '2026-11-01T00:00:00Z', 'Ok',
                         'Ok', ARRAY[]::text[], 'Ok', 'Unknown', ARRAY[]::text[],
                         false, 604800, 'Testing', ARRAY[]::text[], 'NotConfigured', 'Ok', 'NullSpf', 'Ok'),
                        ('unmonitored.example', false, 1, '2026-11-01T00:00:00Z', 'Ok',
                         'Ok', ARRAY[]::text[], 'Ok', 'Unknown', ARRAY[]::text[],
                         false, 604800, 'Testing', ARRAY[]::text[], 'NotConfigured', 'Ok', 'NullSpf', 'Ok');
                    """);
            }
            await using var after = new DotMarcDbContext(options);
            await after.Database.MigrateAsync();
            var domains = await after.Domains.OrderBy(domain => domain.SortOrder).ToListAsync();
            Assert.All(domains, domain =>
            {
                Assert.Null(domain.IntentProfile);
                Assert.Null(domain.ExpectRegularReportsOverride);
                Assert.False(domain.SendingProhibited);
            });
            Assert.True(DomainIntentProfileResolver.Resolve(domains[0]).ExpectRegularReports);
            Assert.False(DomainIntentProfileResolver.Resolve(domains[1]).ExpectRegularReports);
        }
    }
}
