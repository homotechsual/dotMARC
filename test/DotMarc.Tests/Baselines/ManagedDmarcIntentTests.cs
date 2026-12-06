using System.Security.Claims;
using DotMarc.Audit;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DotMarc.Tests.Baselines;

[Collection("Postgres")]
public sealed class ManagedDmarcIntentTests(PostgresContainerFixture fixture)
{
    private static DotMarcDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connection).Options);
    private static readonly ClaimsPrincipal User = new(new ClaimsIdentity([], "Test"));
    private static readonly PolicyNamedAuthorizationService Authorization = new(nameof(Permission.DomainsEdit), nameof(Permission.BaselinesManage));
    private static readonly AuditActor Actor = AuditActor.ForUser("reviewer", null, "Reviewer");

    [Fact]
    public async Task ConfirmationSavesDomainOverrideWithoutChangingSharedBaselineOrAcceptingOldObservation()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            int id, otherId, baselineId;
            await using (var setup = Context(connection))
            {
                await setup.Database.MigrateAsync();
                var baseline = await setup.DomainBaselines.SingleAsync(b => b.SystemIntentProfile == DomainIntentProfile.Active);
                var domain = new Domain { Name = "one.example", DomainBaseline = baseline, DmarcCheckStatus = DmarcCheckStatus.Ok,
                    DmarcCheckedUtc = DateTimeOffset.UtcNow, DmarcPolicy = DmarcPolicyLevel.None };
                var other = new Domain { Name = "two.example", DomainBaseline = baseline };
                setup.Domains.AddRange(domain, other);
                await setup.SaveChangesAsync();
                (id, otherId, baselineId) = (domain.Id, other.Id, baseline.Id);
            }
            string savedSnapshot;
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Id == id);
                var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync();
                var snapshot = ManagedDmarcIntent.Snapshot(domain, settings);
                savedSnapshot = await ManagedDmarcIntent.SaveAsync(db, User, Authorization, Actor, id, snapshot,
                    new(DmarcPolicyLevel.Reject, DmarcPolicyLevel.Quarantine), true,
                    overridesJson: DmarcRecordOverrides.ParseInput("adkim=s\n-ruf"));
            }
            await using var verify = Context(connection);
            var stored = await verify.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Id == id);
            var storedSettings = await verify.DnsRecordSettings.AsNoTracking().SingleAsync();
            Assert.Equal(savedSnapshot, ManagedDmarcIntent.Snapshot(stored, storedSettings));
            Assert.Equal(baselineId, stored.DomainBaselineId);
            Assert.Equal(new DmarcTarget(DmarcPolicyLevel.Reject, DmarcPolicyLevel.Quarantine), stored.DmarcTarget);
            Assert.Equal("adkim=s\n-ruf", DmarcRecordOverrides.Format(stored.DmarcRecordOverridesJson));
            Assert.Null(stored.DmarcCheckedUtc);
            Assert.Equal(DmarcCheckStatus.NotChecked, stored.DmarcCheckStatus);
            var otherStored = await verify.Domains.AsNoTracking().SingleAsync(d => d.Id == otherId);
            Assert.Equal(baselineId, otherStored.DomainBaselineId);
            Assert.Null(otherStored.DmarcTarget);
            Assert.Null(otherStored.DmarcRecordOverridesJson);
            Assert.Single(await verify.AuditEntries.Where(entry => entry.Action == AuditActions.DmarcIntentConfirmed && entry.ActorName == "Reviewer").ToListAsync());
        }
    }

    [Fact]
    public async Task ChangedOrUnauthorizedReviewDoesNotSaveIntent()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var domain = new Domain { Name = "stale.example" };
            db.Domains.Add(domain);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            var current = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync();
            var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync();
            var snapshot = ManagedDmarcIntent.Snapshot(current, settings);
            var id = current.Id;
            await db.Domains.Where(d => d.Id == id).ExecuteUpdateAsync(setters => setters.SetProperty(d => d.TargetDmarcPolicy, DmarcPolicyLevel.Quarantine));
            await Assert.ThrowsAsync<StaleBaselinePreviewException>(() => ManagedDmarcIntent.SaveAsync(db, User, Authorization, Actor, id,
                snapshot, new(DmarcPolicyLevel.Reject, null), true));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ManagedDmarcIntent.SaveAsync(db, User,
                new PolicyNamedAuthorizationService(nameof(Permission.DomainsEdit)), Actor, id, snapshot, new(DmarcPolicyLevel.Reject, null), true));
            Assert.Equal(DmarcPolicyLevel.Quarantine, (await db.Domains.AsNoTracking().SingleAsync()).TargetDmarcPolicy);
            Assert.Empty(await db.AuditEntries.ToListAsync());
        }
    }
}
