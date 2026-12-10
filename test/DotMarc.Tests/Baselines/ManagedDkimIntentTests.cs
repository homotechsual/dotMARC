using System.Security.Claims;
using DotMarc.Audit;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace DotMarc.Tests.Baselines;

[Collection("Postgres")]
public sealed class ManagedDkimIntentTests(PostgresContainerFixture fixture)
{
    private static DotMarcDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connection)
            .ConfigureWarnings(warnings => warnings.Throw(RelationalEventId.MultipleCollectionIncludeWarning)).Options);
    private static readonly ClaimsPrincipal User = new(new ClaimsIdentity([], "Test"));
    private static readonly PolicyNamedAuthorizationService Authorization = new(nameof(Permission.DomainsEdit));
    private static readonly AuditActor Actor = AuditActor.ForUser("reviewer", null, "Reviewer");

    [Fact]
    public async Task ConfirmedIntentIsScopedAuditedAndUnverifiedAndRetryDoesNotDuplicateChanges()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            int domainId, otherId, baselineId;
            await using (var setup = Context(connection))
            {
                await setup.Database.MigrateAsync();
                var baseline = await setup.DomainBaselines.SingleAsync(b => b.SystemIntentProfile == DomainIntentProfile.Active);
                var domain = new Domain { Name = "one.example", DomainBaseline = baseline, DkimSelectors = ["old"],
                    DkimCheckedUtc = DateTimeOffset.UtcNow, DkimCheckStatus = DkimCheckStatus.Ok,
                    DkimRecords = [new() { Selector = "old", RecordType = DkimRecordType.Cname, Value = "old.example.net" }] };
                var other = new Domain { Name = "two.example", DomainBaseline = baseline, DkimSelectors = ["other"] };
                setup.Domains.AddRange(domain, other);
                await setup.SaveChangesAsync();
                (domainId, otherId, baselineId) = (domain.Id, other.Id, baseline.Id);
            }
            var records = new[] { new DkimRecordInput("selector1", DkimRecordType.Cname, "new.example.net.") };
            await using (var db = Context(connection))
            {
                var original = await db.Domains.AsNoTracking().Include(d => d.DkimRecords).SingleAsync(d => d.Id == domainId);
                var snapshot = ManagedDkimIntent.Snapshot(original);
                ManagedDkimIntent.ApplyDraft(original, ["selector1"], records);
                Assert.Equal(["selector1"], original.DkimSelectors);
                Assert.Equal(["old"], (await db.Domains.AsNoTracking().SingleAsync(d => d.Id == domainId)).DkimSelectors);
                await ManagedDkimIntent.SaveAsync(db, User, Authorization, Actor, domainId, snapshot, ["selector1"], records, true);
            }
            await using (var verify = Context(connection))
            {
                var domain = await verify.Domains.AsNoTracking().Include(d => d.DkimRecords).SingleAsync(d => d.Id == domainId);
                Assert.Equal(baselineId, domain.DomainBaselineId);
                Assert.Equal(["selector1"], domain.DkimSelectors);
                Assert.Equal("new.example.net", Assert.Single(domain.DkimRecords).Value);
                Assert.Null(domain.DkimCheckedUtc);
                Assert.Equal(DkimCheckStatus.NotConfigured, domain.DkimCheckStatus);
                var other = await verify.Domains.AsNoTracking().SingleAsync(d => d.Id == otherId);
                Assert.Equal(baselineId, other.DomainBaselineId);
                Assert.Equal(["other"], other.DkimSelectors);
                Assert.Equal(3, await verify.AuditEntries.CountAsync());
                Assert.Single(await verify.AuditEntries.Where(entry => entry.Action == AuditActions.DkimIntentConfirmed && entry.ActorName == "Reviewer").ToListAsync());
                await ManagedDkimIntent.SaveAsync(verify, User, Authorization, Actor, domainId, ManagedDkimIntent.Snapshot(domain),
                    ["selector1"], records, true);
                Assert.Equal(4, await verify.AuditEntries.CountAsync());
            }
        }
    }

    [Fact]
    public async Task StaleReviewAndFailedRecordWriteNeverLeavePartialIntentOrAudit()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            int id;
            await using (var setup = Context(connection))
            {
                await setup.Database.MigrateAsync();
                var domain = new Domain { Name = "failure.example", DkimSelectors = ["old"],
                    DkimRecords = [new() { Selector = "old", RecordType = DkimRecordType.Cname, Value = "old.example.net" }] };
                setup.Domains.Add(domain);
                await setup.SaveChangesAsync();
                id = domain.Id;
                await setup.Database.ExecuteSqlRawAsync("""ALTER TABLE "DomainDkimRecords" ADD CONSTRAINT "test_reject_dkim" CHECK ("Value" <> 'blocked.example.net')""");
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.AsNoTracking().Include(d => d.DkimRecords).SingleAsync(d => d.Id == id);
                var records = new[] { new DkimRecordInput("new", DkimRecordType.Cname, "blocked.example.net") };
                await Assert.ThrowsAsync<StaleBaselinePreviewException>(() =>
                    ManagedDkimIntent.SaveAsync(db, User, Authorization, Actor, id, "stale", ["new"], records, true));
                await Assert.ThrowsAsync<DbUpdateException>(() =>
                    ManagedDkimIntent.SaveAsync(db, User, Authorization, Actor, id, ManagedDkimIntent.Snapshot(domain), ["new"], records, true));
            }
            await using var verify = Context(connection);
            var stored = await verify.Domains.AsNoTracking().Include(d => d.DkimRecords).SingleAsync(d => d.Id == id);
            Assert.Equal(["old"], stored.DkimSelectors);
            Assert.Equal("old.example.net", Assert.Single(stored.DkimRecords).Value);
            Assert.Empty(await verify.AuditEntries.ToListAsync());
        }
    }
}
