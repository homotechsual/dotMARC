using System.Security.Claims;
using DotMarc.Audit;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.DnsPush;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotMarc.Tests.Baselines;

[Collection("Postgres")]
public sealed class ManagedGroupDkimIntentTests(PostgresContainerFixture fixture)
{
    private static DotMarcDbContext Context(string connection) => new(new DbContextOptionsBuilder<DotMarcDbContext>()
        .UseNpgsql(connection).ConfigureWarnings(warnings => warnings.Throw(RelationalEventId.MultipleCollectionIncludeWarning)).Options);
    private static readonly ClaimsPrincipal User = new(new ClaimsIdentity([], "Test"));
    private static readonly PolicyNamedAuthorizationService Authorization = new(nameof(Permission.DomainsEdit), nameof(Permission.BaselinesManage));
    private static readonly AuditActor Actor = AuditActor.ForUser("reviewer", null, "Reviewer");

    [Fact]
    public async Task ReviewSavesSharedSelectorsAndPushesOnlyEachMembersOwnRecords()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var builder = new PerDomainBuilder();
            var provider = new FakeDnsPushProvider("cloudflare");
            provider.ResultsByZone["two.example"] = new(DnsPushOutcome.ProviderError, "provider rejected");
            var planner = new DnsPushPlanner(new ScriptedDnsProviderDetector());
            var managed = new ManagedGroupDkimIntent(planner, [builder], [provider], TimeProvider.System);
            var batches = new DnsPushBatchService(planner, [builder], [provider]);
            int groupId, oneId, twoId, staleId, overrideId, missingId;
            await using (var setup = Context(connection))
            {
                await setup.Database.MigrateAsync();
                var group = new Group { Name = "Client" };
                var one = MakeDomain("one.example", group, null);
                var two = MakeDomain("two.example", group, null);
                var stale = MakeDomain("stale.example", group, null);
                var overridden = MakeDomain("override.example", group, "override.keys.example");
                overridden.DkimSelectors = ["custom"];
                var missing = MakeDomain("missing.example", group, null);
                setup.Domains.AddRange(one, two, stale, overridden, missing);
                await setup.SaveChangesAsync();
                (groupId, oneId, twoId, staleId, overrideId, missingId) = (group.Id, one.Id, two.Id, stale.Id, overridden.Id, missing.Id);
            }
            GroupDkimReview review;
            await using (var db = Context(connection))
                review = await managed.ReviewAsync(db, User, Authorization, groupId, ["selector1"], recordDrafts:
                    new Dictionary<int, IReadOnlyList<DkimRecordInput>>
                    {
                        [oneId] = [new("selector1", DkimRecordType.Cname, "one.keys.example")],
                        [twoId] = [new("selector1", DkimRecordType.Cname, "two.keys.example")],
                        [staleId] = [new("selector1", DkimRecordType.Cname, "stale.keys.example")]
                    });
            Assert.Equal("dkim-domain-override", review.Domains.Single(row => row.DomainId == overrideId).Detail);
            Assert.Equal("dkim-incomplete", review.Domains.Single(row => row.DomainId == missingId).Detail);
            Assert.Contains("one.keys.example", Assert.Single(review.Domains.Single(row => row.DomainId == oneId).Records));
            await using (var db = Context(connection))
            {
                Assert.Empty((await db.Groups.SingleAsync()).DkimSelectors);
                Assert.Empty(await db.DomainDkimRecords.Where(record => record.DomainId == oneId || record.DomainId == twoId).ToListAsync());
                Assert.Empty(await db.DnsPushBatches.ToListAsync());
            }
            IReadOnlyList<Guid> ids;
            await using (var db = Context(connection))
                ids = await managed.ConfirmAsync(db, User, Authorization, Actor, review);
            Guid batchId;
            await using (var db = Context(connection))
            {
                Assert.Equal(["selector1"], (await db.Groups.SingleAsync()).DkimSelectors);
                var records = await db.DomainDkimRecords.Where(record => record.DomainId == oneId || record.DomainId == twoId).ToDictionaryAsync(record => record.DomainId);
                Assert.Equal("one.keys.example", records[oneId].Value);
                Assert.Equal("two.keys.example", records[twoId].Value);
                var domains = await db.Domains.ToDictionaryAsync(domain => domain.Id);
                Assert.Null(domains[oneId].DkimCheckedUtc);
                Assert.NotNull(domains[overrideId].DkimCheckedUtc);
                Assert.Null(domains[missingId].DkimCheckedUtc);
                var saved = await db.DnsPushBatches.Include(batch => batch.Domains).ToListAsync();
                batchId = saved.Single(batch => batch.Provider == "cloudflare").Id;
                Assert.Equal(2, saved.Single(batch => batch.Provider == "manual").Domains.Count);
                Assert.Contains(ids, id => id == batchId);
            }
            await using (var db = Context(connection))
            {
                await batches.SetIncludedAsync(db, Actor, batchId, [oneId, twoId, staleId]);
                Assert.True(await DnsPushBatchGate.ClaimAsync(db, batchId, DateTimeOffset.UtcNow, CancellationToken.None));
            }
            await using (var db = Context(connection))
                await GroupManagementService.SetDomainGroupsAsync(db, Actor, staleId, []);
            var factory = new FakeDbContextFactory(connection);
            var runner = new DnsPushBatchRunner(factory, planner, [builder], new AuditRecorder(factory, NullLogger<AuditRecorder>.Instance));
            await runner.RunAsync(batchId, new FakeDnsPushProvider.Session(), provider, Actor, TimeSpan.Zero, CancellationToken.None);
            await using var verify = Context(connection);
            var result = await verify.DnsPushBatches.Include(batch => batch.Domains).SingleAsync(batch => batch.Id == batchId);
            Assert.Equal(DnsPushBatchDomainStatus.Pushed, result.Domains.Single(row => row.DomainId == oneId).Status);
            Assert.Equal(DnsPushBatchDomainStatus.Failed, result.Domains.Single(row => row.DomainId == twoId).Status);
            Assert.Equal(DnsPushBatchDomainStatus.ChangedSinceReview, result.Domains.Single(row => row.DomainId == staleId).Status);
            Assert.Equal(2, provider.Pushes.Count);
            Assert.Null((await verify.Domains.SingleAsync(domain => domain.Id == oneId)).DkimCheckedUtc);
            var retry = await batches.CreateAsync(verify, Actor, "cloudflare", "dkim", [staleId], scopeGroupId: groupId);
            Assert.Equal("group-membership-changed", Assert.Single(retry.Domains).Detail);
        }
    }

    [Fact]
    public async Task MembershipChangeOrFailedPersistenceCannotPartiallySaveIntent()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var managed = new ManagedGroupDkimIntent(new DnsPushPlanner(new ScriptedDnsProviderDetector()),
                [new PerDomainBuilder()], [new FakeDnsPushProvider("cloudflare")], TimeProvider.System);
            int groupId, domainId;
            await using (var db = Context(connection))
            {
                await db.Database.MigrateAsync();
                var group = new Group { Name = "Client" };
                var domain = MakeDomain("one.example", group, null);
                db.Domains.Add(domain);
                await db.SaveChangesAsync();
                groupId = group.Id;
                domainId = domain.Id;
            }
            GroupDkimReview stale;
            await using (var db = Context(connection))
                stale = await managed.ReviewAsync(db, User, Authorization, groupId, ["selector1"]);
            await using (var db = Context(connection))
            {
                var group = await db.Groups.SingleAsync();
                db.Domains.Add(MakeDomain("new.example", group, "new.keys.example"));
                await db.SaveChangesAsync();
            }
            await using (var db = Context(connection))
                await Assert.ThrowsAsync<StaleBaselinePreviewException>(() => managed.ConfirmAsync(db, User, Authorization, Actor, stale));
            GroupDkimReview current;
            await using (var db = Context(connection))
            {
                current = await managed.ReviewAsync(db, User, Authorization, groupId, ["selector1"], recordDrafts:
                    new Dictionary<int, IReadOnlyList<DkimRecordInput>>
                    {
                        [domainId] = [new("selector1", DkimRecordType.Cname, "one.keys.example")]
                    });
                await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "DnsPushBatches" ADD CONSTRAINT "test_reject_group_dkim" CHECK ("ScopeGroupId" IS NULL)""");
            }
            await using (var db = Context(connection))
                await Assert.ThrowsAsync<DbUpdateException>(() => managed.ConfirmAsync(db, User, Authorization, Actor, current));
            await using var verify = Context(connection);
            Assert.Empty((await verify.Groups.SingleAsync()).DkimSelectors);
            Assert.Empty(await verify.DomainDkimRecords.Where(record => record.DomainId == domainId).ToListAsync());
            Assert.All(await verify.Domains.ToListAsync(), domain => Assert.NotNull(domain.DkimCheckedUtc));
            Assert.Empty(await verify.DnsPushBatches.ToListAsync());
            Assert.Empty(await verify.AuditEntries.ToListAsync());
        }
    }

    [Fact]
    public void ResolutionCombinesGroupsAndHonoursEvenAnExplicitEmptyOverride()
    {
        var domain = new Domain { Name = "example.com", Groups = [
            new() { Id = 1, Name = "one", DkimSelectors = ["a", "b"] },
            new() { Id = 2, Name = "two", DkimSelectors = ["B", "c"] }
        ] };
        Assert.Equal(["a", "b", "c"], DkimSelectorResolver.Resolve(domain));
        domain.DkimSelectorsOverride = true;
        Assert.Empty(DkimSelectorResolver.Resolve(domain));
        domain.DkimSelectors = ["custom"];
        Assert.Equal(["custom"], DkimSelectorResolver.Resolve(domain));
    }

    [Fact]
    public async Task MembershipChangesInvalidateOnlyChangedEffectiveSelectors()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            int groupId, inheritedId, overriddenId;
            await using (var db = Context(connection))
            {
                await db.Database.MigrateAsync();
                var group = new Group { Name = "Client", DkimSelectors = ["selector1"] };
                var inherited = MakeDomain("inherited.example", group, null);
                var overridden = MakeDomain("override.example", group, null);
                overridden.DkimSelectors = ["custom"];
                db.Domains.AddRange(inherited, overridden);
                await db.SaveChangesAsync();
                (groupId, inheritedId, overriddenId) = (group.Id, inherited.Id, overridden.Id);
            }
            await using (var db = Context(connection))
            {
                await GroupManagementService.SetDomainGroupsAsync(db, Actor, inheritedId, []);
                await GroupManagementService.SetDomainGroupsAsync(db, Actor, overriddenId, []);
            }
            await using var verify = Context(connection);
            var inheritedDomain = await verify.Domains.SingleAsync(domain => domain.Id == inheritedId);
            var overriddenDomain = await verify.Domains.SingleAsync(domain => domain.Id == overriddenId);
            Assert.Null(inheritedDomain.DkimCheckedUtc);
            Assert.NotNull(overriddenDomain.DkimCheckedUtc);
            inheritedDomain.DkimCheckedUtc = DateTimeOffset.UtcNow;
            inheritedDomain.DkimCheckStatus = DkimCheckStatus.Ok;
            await verify.SaveChangesAsync();
            await GroupManagementService.SetDomainGroupsAsync(verify, Actor, inheritedId, [groupId]);
            Assert.Null(inheritedDomain.DkimCheckedUtc);
        }
    }

    private static Domain MakeDomain(string name, Group group, string? value) => new()
    {
        Name = name, Groups = [group], DnsProvider = DetectedDnsProvider.Cloudflare,
        DkimCheckStatus = DkimCheckStatus.Ok, DkimCheckedUtc = DateTimeOffset.UtcNow,
        DkimRecords = value is null ? [] : [new() { Selector = "selector1", RecordType = DkimRecordType.Cname, Value = value }]
    };

    private sealed class PerDomainBuilder : IDnsChangeBuilder
    {
        public string Target => "dkim";
        public string RequiredPolicy => "DomainsEdit";
        public bool WritesToDomainZone => true;
        public Task<DnsChangePlan> BuildAsync(DnsPushRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(DnsChangePlan.Of(new DnsRecordChange(DnsRecordChangeKind.Create, "CNAME",
                $"selector1._domainkey.{request.Domain.Name}", request.Domain.DkimRecords.Single().Value, null, request.DomainZone!)));
    }
}
