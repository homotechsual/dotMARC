using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using MudBlazor;
using Xunit;

namespace DotMarc.Tests.Baselines;

[Collection("Postgres")]
public sealed class IntentProfileTagTests(PostgresContainerFixture fixture) : IAsyncLifetime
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

    private DotMarcDbContext CreateContext() => new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(_connectionString).Options);

    [Fact]
    public async Task DerivedMembershipTracksOverridesConflictsMembershipAndDeletion()
    {
        int domainId, firstId, secondId, activeId, parkedId;
        await using (var db = CreateContext())
        {
            var first = new Group { Name = "first", IntentProfile = DomainIntentProfile.Active };
            var second = new Group { Name = "second", IntentProfile = DomainIntentProfile.Active };
            var domain = new Domain { Name = "intent.example", Groups = [first, second] };
            db.Domains.Add(domain);
            await db.SaveChangesAsync();
            (domainId, firstId, secondId) = (domain.Id, first.Id, second.Id);
            activeId = await db.Tags.Where(tag => tag.SystemIntentProfile == DomainIntentProfile.Active).Select(tag => tag.Id).SingleAsync();
            parkedId = await db.Tags.Where(tag => tag.SystemIntentProfile == DomainIntentProfile.Parked).Select(tag => tag.Id).SingleAsync();
        }

        async Task AssertTags(params int[] ids)
        {
            await using var db = CreateContext();
            var actual = await db.Domains.Where(domain => domain.Id == domainId).SelectMany(domain => domain.Tags.Select(tag => tag.Id)).ToListAsync();
            Assert.Equal(ids.Order(), actual.Order());
        }

        await AssertTags(activeId);
        await using (var db = CreateContext())
        {
            await DomainIntentProfileService.SetGroupAsync(db, TestActors.Admin, secondId, DomainIntentProfile.Parked);
        }
        await AssertTags();
        await using (var db = CreateContext())
        {
            await DomainIntentProfileService.SetDomainAsync(db, TestActors.Admin, domainId, DomainIntentProfile.Parked, null);
        }
        await AssertTags(parkedId);
        await using (var db = CreateContext())
        {
            await DomainIntentProfileService.SetDomainAsync(db, TestActors.Admin, domainId, null, null);
            await GroupManagementService.SetDomainGroupsAsync(db, TestActors.Admin, domainId, [firstId]);
        }
        await AssertTags(activeId);
        await using (var db = CreateContext())
        {
            Assert.Equal(GroupManagementService.RemoveGroupResult.Removed, await GroupManagementService.RemoveGroupAsync(db, TestActors.Admin, firstId));
        }
        await AssertTags();
    }

    [Fact]
    public async Task ConcurrentGroupChangesAreReflectedWithoutMaterialisationRaces()
    {
        int domainId, firstId, secondId;
        await using (var db = CreateContext())
        {
            var first = new Group { Name = "concurrent first" };
            var second = new Group { Name = "concurrent second" };
            var domain = new Domain { Name = "concurrent.example", Groups = [first, second] };
            db.Domains.Add(domain);
            await db.SaveChangesAsync();
            (domainId, firstId, secondId) = (domain.Id, first.Id, second.Id);
        }

        async Task Assign(int id, DomainIntentProfile profile)
        {
            await using var db = CreateContext();
            await DomainIntentProfileService.SetGroupAsync(db, TestActors.Admin, id, profile);
        }
        await Task.WhenAll(Assign(firstId, DomainIntentProfile.Active), Assign(secondId, DomainIntentProfile.Parked));

        await using var verify = CreateContext();
        var verifiedDomain = await verify.Domains.AsNoTracking().Include(item => item.Groups).Include(item => item.Tags).SingleAsync(item => item.Id == domainId);
        Assert.True(DomainIntentProfileResolver.Resolve(verifiedDomain).Conflict);
        Assert.Empty(verifiedDomain.Tags);
    }

    [Fact]
    public async Task SameNamedUserTagIsIndependentAndCannotChangePreset()
    {
        int domainId, userId, systemId, parkedId;
        await using (var db = CreateContext())
        {
            var user = new Tag { Name = "Active", Color = Color.Dark };
            var domain = new Domain { Name = "collision.example", IntentProfile = DomainIntentProfile.Active, Tags = [user] };
            db.Domains.Add(domain);
            await db.SaveChangesAsync();
            (domainId, userId) = (domain.Id, user.Id);
            systemId = await db.Tags.Where(tag => tag.SystemIntentProfile == DomainIntentProfile.Active).Select(tag => tag.Id).SingleAsync();
            parkedId = await db.Tags.Where(tag => tag.SystemIntentProfile == DomainIntentProfile.Parked).Select(tag => tag.Id).SingleAsync();
        }

        await using (var db = CreateContext())
        {
            await TagManagementService.SetDomainTagsAsync(db, TestActors.Admin, domainId, []);
            await TagManagementService.SetDomainTagsAsync(db, TestActors.Admin, domainId, [systemId]);
            await Assert.ThrowsAsync<InvalidOperationException>(() => TagManagementService.SetDomainTagsAsync(db, TestActors.Admin, domainId, [parkedId]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => TagManagementService.RemoveTagAsync(db, TestActors.Admin, systemId));
            await Assert.ThrowsAsync<InvalidOperationException>(() => TagManagementService.UpdateTagAsync(db, TestActors.Admin, systemId, "renamed", Color.Dark));
        }
        await using (var db = CreateContext())
        {
            var domain = await db.Domains.Include(domain => domain.Tags).SingleAsync();
            Assert.Equal(systemId, Assert.Single(domain.Tags).Id);
            var user = await db.Tags.SingleAsync(tag => tag.Id == userId);
            Assert.Null(user.SystemIntentProfile);
            Assert.Equal("Active", user.Name);
            Assert.Equal(Color.Dark, user.Color);
        }
    }

    [Fact]
    public async Task DirectSystemTagAndMembershipWritesAreRejected()
    {
        await using var db = CreateContext();
        var domain = new Domain { Name = "protected.example", IntentProfile = DomainIntentProfile.Active };
        db.Domains.Add(domain);
        await db.SaveChangesAsync();
        var id = await db.Tags.Where(tag => tag.SystemIntentProfile == DomainIntentProfile.Active).Select(tag => tag.Id).SingleAsync();
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE "Tags" SET "Name" = 'changed' WHERE "Id" = {id}"""));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "DomainTag" WHERE "DomainsId" = {domain.Id} AND "TagsId" = {id}"""));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
            db.Database.ExecuteSqlInterpolatedAsync($"""INSERT INTO "DomainTagManual" ("DomainsId", "TagsId") VALUES ({domain.Id}, {id})"""));
    }

    [Fact]
    public async Task DeletingDomainWithLoadedTagsKeepsPreset()
    {
        await using var db = CreateContext();
        var domain = new Domain { Name = "delete.example", IntentProfile = DomainIntentProfile.Active };
        db.Domains.Add(domain);
        await db.SaveChangesAsync();
        await db.Entry(domain).Collection(item => item.Tags).LoadAsync();
        await DomainManagementService.RemoveDomainAsync(db, TestActors.Admin, domain.Id);
        Assert.False(await db.Domains.AnyAsync(item => item.Id == domain.Id));
        Assert.True(await db.Tags.AnyAsync(tag => tag.SystemIntentProfile == DomainIntentProfile.Active));
    }

    [Fact]
    public async Task DerivedTagsWorkForDatabaseFilteringAndRuleScope()
    {
        await using var db = CreateContext();
        db.Domains.AddRange(
            new Domain { Name = "active.example", IntentProfile = DomainIntentProfile.Active },
            new Domain { Name = "parked.example", IntentProfile = DomainIntentProfile.Parked });
        await db.SaveChangesAsync();
        var activeId = await db.Tags.Where(tag => tag.SystemIntentProfile == DomainIntentProfile.Active).Select(tag => tag.Id).SingleAsync();
        var matched = await db.Domains.Include(domain => domain.Groups).Include(domain => domain.Tags)
            .Where(domain => domain.Tags.Any(tag => tag.Id == activeId)).ToListAsync();
        var domain = Assert.Single(matched);
        Assert.Equal("active.example", domain.Name);
        var rule = new AlertRule
        {
            Kind = AlertTypes.MissedReport, Name = "active", Severity = "Warning",
            Scope = [new AlertRuleScopeEntry { Target = AlertRuleScopeTarget.Tag, TargetId = activeId }]
        };
        var facts = new DomainFacts(domain.Id, domain.Groups.Select(group => group.Id).ToHashSet(), domain.Tags.Select(tag => tag.Id).ToHashSet());
        var rules = new AlertRuleSet([rule]);
        Assert.Single(rules.For(AlertTypes.MissedReport, facts));
        var parked = await db.Domains.AsNoTracking().Include(item => item.Groups).Include(item => item.Tags)
            .SingleAsync(item => item.Name == "parked.example");
        var parkedFacts = new DomainFacts(parked.Id, parked.Groups.Select(group => group.Id).ToHashSet(), parked.Tags.Select(tag => tag.Id).ToHashSet());
        Assert.Empty(rules.For(AlertTypes.MissedReport, parkedFacts));
    }

    [Fact]
    public async Task UpgradePreservesCollidingUserTagsAndRejectsDowngrade()
    {
        var (connectionString, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var options = new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connectionString).Options;
            await using (var before = new DotMarcDbContext(options))
            {
                await before.GetService<IMigrator>().MigrateAsync("20261204173830_AddDomainIntentProfiles");
                await before.Database.ExecuteSqlRawAsync("""
                    INSERT INTO "Domains" (
                        "Name", "IsMonitored", "SortOrder", "FirstSeenUtc", "DmarcCheckStatus",
                        "DkimCheckStatus", "DkimSelectors", "DmarcAuthorizationCheckStatus", "DnsProvider", "DnsNameservers",
                        "MtaStsEnabled", "MtaStsMaxAgeSeconds", "MtaStsMode", "MtaStsMxHosts", "MtaStsStatus",
                        "MxCheckStatus", "SpfCheckStatus", "TlsrptCheckStatus")
                    VALUES ('old.example', false, 0, '2026-11-01T00:00:00Z', 'Ok',
                        'Ok', ARRAY[]::text[], 'Ok', 'Unknown', ARRAY[]::text[],
                        false, 604800, 'Testing', ARRAY[]::text[], 'NotConfigured', 'Ok', 'NullSpf', 'Ok');
                    """);
                await before.Database.ExecuteSqlRawAsync("""
                    WITH old_tag AS (INSERT INTO "Tags" ("Name", "Color") VALUES ('Active', 'Dark') RETURNING "Id")
                    INSERT INTO "DomainTag" ("DomainsId", "TagsId")
                    SELECT d."Id", old_tag."Id" FROM old_tag CROSS JOIN "Domains" d WHERE d."Name" = 'old.example'
                    """);
            }
            await using var after = new DotMarcDbContext(options);
            await after.Database.MigrateAsync();
            var tags = await after.Tags.Where(tag => tag.Name == "Active").ToListAsync();
            Assert.Equal(2, tags.Count);
            Assert.Contains(tags, tag => tag.SystemIntentProfile is null && tag.Color == Color.Dark);
            Assert.Contains(tags, tag => tag.SystemIntentProfile == DomainIntentProfile.Active);
            var user = tags.Single(tag => tag.SystemIntentProfile is null);
            Assert.Equal(user.Id, await after.Domains.Where(domain => domain.Name == "old.example")
                .SelectMany(domain => domain.Tags.Select(tag => tag.Id)).SingleAsync());
            var exception = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                after.GetService<IMigrator>().MigrateAsync("20261204094548_AddScheduledTicketDelivery"));
            Assert.Contains("restore a pre-upgrade backup", exception.MessageText);
            Assert.Equal(2, await after.Tags.CountAsync(tag => tag.Name == "Active"));
        }
    }
}
