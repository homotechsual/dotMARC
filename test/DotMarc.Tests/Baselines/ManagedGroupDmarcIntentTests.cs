using System.Security.Claims;
using System.Text.Json;
using DotMarc.Audit;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.DnsPush;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotMarc.Tests.Baselines;

[Collection("Postgres")]
public sealed class ManagedGroupDmarcIntentTests(PostgresContainerFixture fixture)
{
    private static DotMarcDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connection).Options);
    private static readonly ClaimsPrincipal User = new(new ClaimsIdentity([], "Test"));
    private static readonly PolicyNamedAuthorizationService Authorization = new(nameof(Permission.DomainsEdit), nameof(Permission.BaselinesManage));
    private static readonly AuditActor Actor = AuditActor.ForUser("reviewer", null, "Reviewer");

    [Fact]
    public async Task ConfirmationKeepsOverridesAndRecordsPartialOutcomesWithoutClaimingVerification()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var builder = new ScriptedDnsChangeBuilder("dmarc") { DefaultValue = "v=DMARC1; p=reject; rua=mailto:reports@example.com" };
            var provider = new FakeDnsPushProvider("cloudflare");
            provider.ResultsByZone["two.example"] = new(DnsPushOutcome.ProviderError, "provider rejected");
            var planner = new DnsPushPlanner(new ScriptedDnsProviderDetector());
            var managed = new ManagedGroupDmarcIntent(planner, [builder], [provider], TimeProvider.System);
            var batches = new DnsPushBatchService(planner, [builder], [provider]);
            int groupId, oneId, twoId, staleId, overrideId, manualId;
            await using (var setup = Context(connection))
            {
                await setup.Database.MigrateAsync();
                var group = new Group { Name = "Client", TargetDmarcPolicy = DmarcPolicyLevel.None };
                var one = MakeDomain("one.example", group);
                var two = MakeDomain("two.example", group);
                var stale = MakeDomain("stale.example", group);
                var overridden = MakeDomain("override.example", group);
                overridden.TargetDmarcPolicy = DmarcPolicyLevel.Quarantine;
                var manual = MakeDomain("manual.example", group);
                manual.DnsProvider = DetectedDnsProvider.Unknown;
                setup.Domains.AddRange(one, two, stale, overridden, manual);
                await setup.SaveChangesAsync();
                (groupId, oneId, twoId, staleId, overrideId, manualId) = (group.Id, one.Id, two.Id, stale.Id, overridden.Id, manual.Id);
            }
            GroupDmarcReview review;
            await using (var db = Context(connection))
                review = await managed.ReviewAsync(db, User, Authorization, groupId, new(DmarcPolicyLevel.Reject, null));
            Assert.Equal(5, review.Domains.Count);
            Assert.Equal("domain-override", review.Domains.Single(row => row.DomainId == overrideId).Detail);
            Assert.Equal("provider-unavailable", review.Domains.Single(row => row.DomainId == manualId).Detail);
            await using (var db = Context(connection))
            {
                Assert.Equal(DmarcPolicyLevel.None, (await db.Groups.SingleAsync()).TargetDmarcPolicy);
                Assert.Empty(await db.DnsPushBatches.ToListAsync());
            }
            IReadOnlyList<Guid> ids;
            await using (var db = Context(connection))
                ids = await managed.ConfirmAsync(db, User, Authorization, Actor, review);
            Assert.Equal(2, ids.Count);
            Guid batchId;
            await using (var db = Context(connection))
            {
                var saved = await db.DnsPushBatches.Include(batch => batch.Domains).ToListAsync();
                var batch = saved.Single(candidate => candidate.Provider == "cloudflare");
                batchId = batch.Id;
                Assert.Equal(groupId, batch.ScopeGroupId);
                Assert.All(batch.Domains, row => Assert.NotNull(JsonSerializer.Deserialize<DnsPushReview>(row.ReviewJson!)!.IntentSnapshot));
                Assert.Equal(2, saved.Single(candidate => candidate.Provider == "manual").Domains.Count);
                Assert.Null((await db.Domains.SingleAsync(domain => domain.Id == oneId)).DmarcCheckedUtc);
                Assert.NotNull((await db.Domains.SingleAsync(domain => domain.Id == overrideId)).DmarcCheckedUtc);
                Assert.Equal(DmarcPolicyLevel.Reject, (await db.Groups.SingleAsync()).TargetDmarcPolicy);
            }
            await using (var db = Context(connection))
            {
                await batches.SetIncludedAsync(db, Actor, batchId, [oneId, twoId, staleId]);
                Assert.True(await DnsPushBatchGate.ClaimAsync(db, batchId, DateTimeOffset.UtcNow, CancellationToken.None));
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.Include(candidate => candidate.Groups).SingleAsync(candidate => candidate.Id == staleId);
                domain.Groups.Clear();
                await db.SaveChangesAsync();
            }
            var factory = new FakeDbContextFactory(connection);
            var runner = new DnsPushBatchRunner(factory, planner, [builder], new AuditRecorder(factory, NullLogger<AuditRecorder>.Instance));
            await runner.RunAsync(batchId, new FakeDnsPushProvider.Session(), provider, Actor, TimeSpan.Zero, CancellationToken.None);
            await using var verify = Context(connection);
            var finished = await verify.DnsPushBatches.AsNoTracking().Include(batch => batch.Domains).SingleAsync(batch => batch.Id == batchId);
            Assert.Equal(DnsPushBatchDomainStatus.Pushed, finished.Domains.Single(row => row.DomainId == oneId).Status);
            Assert.Equal(DnsPushBatchDomainStatus.Failed, finished.Domains.Single(row => row.DomainId == twoId).Status);
            Assert.Equal(DnsPushBatchDomainStatus.ChangedSinceReview, finished.Domains.Single(row => row.DomainId == staleId).Status);
            Assert.Equal(2, provider.Pushes.Count);
            Assert.Null((await verify.Domains.AsNoTracking().SingleAsync(domain => domain.Id == oneId)).DmarcCheckedUtc);
            var retry = await batches.CreateAsync(verify, Actor, "cloudflare", "dmarc", [staleId], scopeGroupId: groupId);
            Assert.Equal("group-membership-changed", Assert.Single(retry.Domains).Detail);
        }
    }

    [Fact]
    public async Task ChangedMembershipOrPermissionPreventsAnyIntentOrBatchSave()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var builder = new ScriptedDnsChangeBuilder("dmarc");
            var managed = new ManagedGroupDmarcIntent(new DnsPushPlanner(new ScriptedDnsProviderDetector()), [builder],
                [new FakeDnsPushProvider("cloudflare")], TimeProvider.System);
            int id;
            await using (var db = Context(connection))
            {
                await db.Database.MigrateAsync();
                var group = new Group { Name = "Client" };
                db.Domains.Add(MakeDomain("one.example", group));
                await db.SaveChangesAsync();
                id = group.Id;
            }

            GroupDmarcReview review;
            await using (var db = Context(connection))
                review = await managed.ReviewAsync(db, User, Authorization, id, new(DmarcPolicyLevel.Reject, null));
            await using (var db = Context(connection))
            {
                var group = await db.Groups.SingleAsync(candidate => candidate.Id == id);
                db.Domains.Add(MakeDomain("new.example", group));
                await db.SaveChangesAsync();
            }
            await using (var db = Context(connection))
                await Assert.ThrowsAsync<StaleBaselinePreviewException>(() => managed.ConfirmAsync(db, User, Authorization, Actor, review));
            await using (var db = Context(connection))
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => managed.ConfirmAsync(db, User,
                    new PolicyNamedAuthorizationService(nameof(Permission.DomainsEdit)), Actor, review));
            await using var verify = Context(connection);
            Assert.Null((await verify.Groups.SingleAsync()).TargetDmarcPolicy);
            Assert.Empty(await verify.DnsPushBatches.ToListAsync());
            Assert.Empty(await verify.AuditEntries.ToListAsync());
        }
    }

    [Fact]
    public async Task GroupRecordIntentRespectsDomainTagsAndSurfacesOverlappingGroupConflicts()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var builder = new ScriptedDnsChangeBuilder("dmarc");
            var managed = new ManagedGroupDmarcIntent(new DnsPushPlanner(new ScriptedDnsProviderDetector()), [builder],
                [new FakeDnsPushProvider("cloudflare")], TimeProvider.System);
            int groupId, inheritedId, directId, conflictId;
            await using (var db = Context(connection))
            {
                await db.Database.MigrateAsync();
                var group = new Group { Name = "Client" };
                var other = new Group { Name = "Other", DmarcRecordOverridesJson = DmarcRecordOverrides.ParseInput("adkim=r") };
                var inherited = MakeDomain("inherited.example", group);
                var direct = MakeDomain("direct.example", group);
                direct.TargetDmarcPolicy = DmarcPolicyLevel.Reject;
                direct.DmarcRecordOverridesJson = DmarcRecordOverrides.ParseInput("adkim=r");
                var conflict = MakeDomain("conflict.example", group);
                conflict.Groups.Add(other);
                db.Domains.AddRange(inherited, direct, conflict);
                await db.SaveChangesAsync();
                (groupId, inheritedId, directId, conflictId) = (group.Id, inherited.Id, direct.Id, conflict.Id);
            }
            GroupDmarcReview review;
            await using (var db = Context(connection))
                review = await managed.ReviewAsync(db, User, Authorization, groupId, null,
                    overridesJson: DmarcRecordOverrides.ParseInput("adkim=s"));
            Assert.Equal("adkim=s", review.Domains.Single(row => row.DomainId == inheritedId).IntendedOverrides);
            Assert.Equal("domain-override", review.Domains.Single(row => row.DomainId == directId).Detail);
            Assert.Equal("dmarc-override-conflict", review.Domains.Single(row => row.DomainId == conflictId).Detail);
            await using (var db = Context(connection))
                await managed.ConfirmAsync(db, User, Authorization, Actor, review);
            await using var verify = Context(connection);
            Assert.Equal("adkim=s", DmarcRecordOverrides.Format((await verify.Groups.SingleAsync(group => group.Id == groupId)).DmarcRecordOverridesJson));
            Assert.Null((await verify.Domains.SingleAsync(domain => domain.Id == inheritedId)).DmarcCheckedUtc);
            Assert.NotNull((await verify.Domains.SingleAsync(domain => domain.Id == directId)).DmarcCheckedUtc);
            Assert.Null((await verify.Domains.SingleAsync(domain => domain.Id == conflictId)).DmarcCheckedUtc);
        }
    }

    [Fact]
    public async Task FailedBatchPersistenceRollsBackGroupTargetObservationAndAudit()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var builder = new ScriptedDnsChangeBuilder("dmarc");
            var managed = new ManagedGroupDmarcIntent(new DnsPushPlanner(new ScriptedDnsProviderDetector()), [builder],
                [new FakeDnsPushProvider("cloudflare")], TimeProvider.System);
            int id;
            await using (var db = Context(connection))
            {
                await db.Database.MigrateAsync();
                var group = new Group { Name = "Client" };
                db.Domains.Add(MakeDomain("one.example", group));
                await db.SaveChangesAsync();
                id = group.Id;
                await db.Database.ExecuteSqlRawAsync("""ALTER TABLE "DnsPushBatches" ADD CONSTRAINT "test_reject_group" CHECK ("ScopeGroupId" IS NULL)""");
            }
            GroupDmarcReview review;
            await using (var db = Context(connection))
                review = await managed.ReviewAsync(db, User, Authorization, id, new(DmarcPolicyLevel.Reject, null));
            await using (var db = Context(connection))
                await Assert.ThrowsAsync<DbUpdateException>(() => managed.ConfirmAsync(db, User, Authorization, Actor, review));
            await using var verify = Context(connection);
            Assert.Null((await verify.Groups.SingleAsync()).TargetDmarcPolicy);
            Assert.NotNull((await verify.Domains.SingleAsync()).DmarcCheckedUtc);
            Assert.Empty(await verify.DnsPushBatches.ToListAsync());
            Assert.Empty(await verify.AuditEntries.ToListAsync());
        }
    }

    [Fact]
    public async Task RetryingAnEntirelyRefusedGroupBatchStillPreservesUnrelatedValues()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var builder = new DroppingTagBuilder();
            var provider = new FakeDnsPushProvider("cloudflare");
            var planner = new DnsPushPlanner(new ScriptedDnsProviderDetector());
            var managed = new ManagedGroupDmarcIntent(planner, [builder], [provider], TimeProvider.System);
            var batches = new DnsPushBatchService(planner, [builder], [provider]);
            int groupId, domainId;
            await using (var db = Context(connection))
            {
                await db.Database.MigrateAsync();
                var group = new Group { Name = "Client" };
                var domain = MakeDomain("one.example", group);
                db.Domains.Add(domain);
                await db.SaveChangesAsync();
                (groupId, domainId) = (group.Id, domain.Id);
            }
            GroupDmarcReview review;
            await using (var db = Context(connection))
                review = await managed.ReviewAsync(db, User, Authorization, groupId, new(DmarcPolicyLevel.Reject, null));
            Assert.Equal("unmergeable", Assert.Single(review.Domains).Detail);
            IReadOnlyList<Guid> ids;
            await using (var db = Context(connection))
                ids = await managed.ConfirmAsync(db, User, Authorization, Actor, review);
            await using (var db = Context(connection))
            {
                var original = await DnsPushBatchService.GetAsync(db, Actor, Assert.Single(ids));
                var retry = await batches.CreateAsync(db, Actor, original.Provider, original.Target, [domainId], scopeGroupId: original.ScopeGroupId);
                Assert.Equal("unmergeable", Assert.Single(retry.Domains).Detail);
            }
            Assert.All(builder.PreservationRequests, Assert.True);
            Assert.Equal(2, builder.PreservationRequests.Count);
        }
    }

    private sealed class DroppingTagBuilder : IDnsChangeBuilder
    {
        public string Target => "dmarc";
        public string RequiredPolicy => "DomainsEdit";
        public bool WritesToDomainZone => true;
        public List<bool> PreservationRequests { get; } = [];

        public Task<DnsChangePlan> BuildAsync(DnsPushRequest request, CancellationToken cancellationToken)
        {
            PreservationRequests.Add(request.PreserveDmarcDestinations);
            return Task.FromResult(DnsChangePlan.Of(new DnsRecordChange(DnsRecordChangeKind.Merge, "TXT", $"_dmarc.{request.Domain.Name}",
                "v=DMARC1; p=reject", "v=DMARC1; p=none; adkim=s", request.DomainZone!)));
        }
    }

    private static Domain MakeDomain(string name, Group group) => new()
    {
        Name = name, Groups = [group], DnsProvider = DetectedDnsProvider.Cloudflare,
        DmarcCheckStatus = DmarcCheckStatus.Ok, DmarcCheckedUtc = DateTimeOffset.UtcNow
    };
}
