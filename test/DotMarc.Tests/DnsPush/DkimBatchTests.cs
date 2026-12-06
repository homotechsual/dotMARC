using System.Text.Json;
using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.DnsPush;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotMarc.Tests.DnsPush;

[Collection("Postgres")]
public sealed class DkimBatchTests(PostgresContainerFixture fixture)
{
    private static DotMarcDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connection).Options);
    private static readonly AuditActor Actor = AuditActor.ForUser("reviewer", null, "Reviewer");

    [Fact]
    public async Task BatchKeepsEachDomainsRecordsAndReportsPartialFailureWithoutMarkingDnsVerified()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var detector = new ScriptedDnsProviderDetector();
            var builder = new DkimChangeBuilder(new FakeTxtRecordLookup());
            var provider = new FakeDnsPushProvider("cloudflare");
            provider.ResultsByZone["two.example"] = new(DnsPushOutcome.ProviderError, "provider rejected");
            var planner = new DnsPushPlanner(detector);
            var service = new DnsPushBatchService(planner, [builder], [provider]);
            int oneId, twoId, noSendId;
            await using (var setup = Context(connection))
            {
                await setup.Database.MigrateAsync();
                var one = MakeDomain("one.example", "one.target.example");
                var two = MakeDomain("two.example", "two.target.example");
                var noSend = MakeDomain("parked.example", "parked.target.example");
                noSend.SendingProhibited = true;
                setup.Domains.AddRange(one, two, noSend);
                await setup.SaveChangesAsync();
                (oneId, twoId, noSendId) = (one.Id, two.Id, noSend.Id);
            }
            Guid batchId;
            await using (var db = Context(connection))
            {
                var batch = await service.CreateAsync(db, Actor, "cloudflare", "dkim", [oneId, twoId, noSendId]);
                batchId = batch.Id;
                var oneReview = JsonSerializer.Deserialize<DnsPushReview>(batch.Domains.Single(row => row.DomainId == oneId).ReviewJson!)!;
                var twoReview = JsonSerializer.Deserialize<DnsPushReview>(batch.Domains.Single(row => row.DomainId == twoId).ReviewJson!)!;
                Assert.Equal("one.target.example", Assert.Single(oneReview.Additions).Content);
                Assert.Equal("two.target.example", Assert.Single(twoReview.Additions).Content);
                Assert.Equal("dkim-sending", batch.Domains.Single(row => row.DomainId == noSendId).Detail);
            }
            await using (var db = Context(connection))
            {
                await service.SetIncludedAsync(db, Actor, batchId, [oneId, twoId]);
                var domains = await db.Domains.AsNoTracking().Where(domain => domain.Id == oneId || domain.Id == twoId).ToListAsync();
                Assert.All(domains, domain => Assert.Null(domain.DkimCheckedUtc));
                Assert.Equal(2, await db.AuditEntries.CountAsync(entry => entry.Action == AuditActions.DkimIntentConfirmed));
                Assert.True(await DnsPushBatchGate.ClaimAsync(db, batchId, DateTimeOffset.UtcNow, CancellationToken.None));
            }
            var runner = new DnsPushBatchRunner(new FakeDbContextFactory(connection), planner, [builder],
                new AuditRecorder(new FakeDbContextFactory(connection), NullLogger<AuditRecorder>.Instance));
            await runner.RunAsync(batchId, new FakeDnsPushProvider.Session(), provider, Actor, TimeSpan.Zero, CancellationToken.None);
            await using var verify = Context(connection);
            var result = await verify.DnsPushBatches.AsNoTracking().Include(batch => batch.Domains).SingleAsync(batch => batch.Id == batchId);
            Assert.Equal(DnsPushBatchDomainStatus.Pushed, result.Domains.Single(row => row.DomainId == oneId).Status);
            Assert.Equal(DnsPushBatchDomainStatus.Failed, result.Domains.Single(row => row.DomainId == twoId).Status);
            Assert.Equal(["one.target.example", "two.target.example"], provider.Pushes.Select(push => Assert.Single(push.Changes).DesiredValue));
        }
    }

    [Fact]
    public async Task ChangedSelectorIntentPreventsConfirmationAndPreservesPreviousEvidence()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var builder = new DkimChangeBuilder(new FakeTxtRecordLookup());
            var service = new DnsPushBatchService(new DnsPushPlanner(new ScriptedDnsProviderDetector()), [builder], [new FakeDnsPushProvider("cloudflare")]);
            int id;
            Guid batchId;
            await using (var setup = Context(connection))
            {
                await setup.Database.MigrateAsync();
                var domain = MakeDomain("stale.example", "one.target.example");
                setup.Domains.Add(domain);
                await setup.SaveChangesAsync();
                id = domain.Id;
            }
            await using (var db = Context(connection)) batchId = (await service.CreateAsync(db, Actor, "cloudflare", "dkim", [id])).Id;
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.SingleAsync(d => d.Id == id);
                domain.DkimSelectors.Add("extra");
                await db.SaveChangesAsync();
            }
            await using (var db = Context(connection))
                await Assert.ThrowsAsync<DnsPushBatchException>(() => service.SetIncludedAsync(db, Actor, batchId, [id]));
            await using var verify = Context(connection);
            Assert.NotNull((await verify.Domains.AsNoTracking().SingleAsync(d => d.Id == id)).DkimCheckedUtc);
            Assert.Empty(await verify.AuditEntries.ToListAsync());
        }
    }

    private static Domain MakeDomain(string name, string target) => new()
    {
        Name = name, DkimSelectors = ["selector1"], DkimCheckStatus = DkimCheckStatus.Ok, DkimCheckedUtc = DateTimeOffset.UtcNow,
        DkimRecords = [new() { Selector = "selector1", RecordType = DkimRecordType.Cname, Value = target }]
    };
}
