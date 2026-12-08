using DotMarc.Demo;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.DnsPush;
using DotMarc.Graph;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DotMarc.Tests.Demo;

public sealed class DemoDnsPushTests
{
    [Fact]
    public async Task DemoAuthorizationReturnsOnlyToTheCallbackAndPreservesState()
    {
        var provider = new DemoDnsPushProvider("cloudflare", new());
        var url = new Uri(await provider.BuildAuthorizationUrlAsync("signed+state/value", "challenge", "https://demo.example/dns-push/cloudflare/callback"));
        Assert.Equal("demo.example", url.Host);
        Assert.Equal("/dns-push/cloudflare/callback", url.AbsolutePath);
        Assert.Equal("signed+state/value", Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url.Query)["state"]);
    }

    [Fact]
    public async Task DemoDiscoveryListsOnlySimulatedRecordsAndReportsIncompleteInventory()
    {
        var records = new DemoDnsRecords();
        records.Set(new(DnsRecordChangeKind.Create, "TXT", "s._domainkey.example.com", "v=DKIM1", null, "example.com"));
        records.Set(new(DnsRecordChangeKind.Create, "CNAME", "*._domainkey.example.com", "target.example", null, "example.com"));
        records.Set(new(DnsRecordChangeKind.Create, "TXT", "other._domainkey.other.example.com", "v=DKIM1", null, "example.com"));
        var provider = new DemoDnsPushProvider("cloudflare", records);
        var session = await provider.ExchangeAsync("demo-code", "", "", CancellationToken.None);
        var result = await provider.DiscoverDkimAsync(session.Session!, "example.com", "example.com", CancellationToken.None);
        Assert.False(result.Complete);
        Assert.Contains("not a live DNS zone", result.Error);
        Assert.Equal([new("*", "CNAME"), new("s", "TXT")], result.Records.OrderBy(record => record.Selector));
        var other = new DemoDnsPushProvider("azure-dns", records);
        Assert.False((await other.DiscoverDkimAsync(session.Session!, "example.com", "example.com", CancellationToken.None)).Complete);
    }

    [Collection("Postgres")]
    public sealed class DemoDmarcLookupTests(PostgresContainerFixture fixture)
    {
        [Fact]
        public async Task ChangingDesiredTargetDoesNotChangePublishedDemoDns()
        {
            var (connection, cleanup) = await fixture.CreateDatabaseAsync();
            await using (cleanup)
            {
                var factory = new FakeDbContextFactory(connection);
                await using (var db = await factory.CreateDbContextAsync())
                {
                    await db.Database.MigrateAsync();
                    db.Domains.Add(new Domain { Name = "aurora-retail.example" });
                    await db.SaveChangesAsync();
                }
                var records = new DemoDnsRecords();
                var target = new FakeDmarcTargetReader { Target = new(DmarcPolicyLevel.Quarantine, DmarcPolicyLevel.Quarantine, DmarcTargetSource.System, [], null, null) };
                var lookup = new DemoDmarcTxtLookup(records, Options.Create(new GraphOptions
                    { MailboxAddress = "dmarc@example.com", ClientId = "demo", TenantId = "demo", ClientSecret = "demo" }),
                    factory, new FakeDnsRecordSettingsReader(), target);

                var before = await lookup.LookupAsync("aurora-retail.example", CancellationToken.None);
                target.Target = new(DmarcPolicyLevel.Reject, DmarcPolicyLevel.Reject, DmarcTargetSource.Group, [], null, null);
                Assert.Equal(before.DirectValue, (await lookup.LookupAsync("aurora-retail.example", CancellationToken.None)).DirectValue);

                records.Set(new(DnsRecordChangeKind.Merge, "TXT", "_dmarc.aurora-retail.example",
                    "v=DMARC1; p=reject; rua=mailto:dmarc@example.com", before.DirectValue, "aurora-retail.example"));
                Assert.Contains("p=reject", (await lookup.LookupAsync("aurora-retail.example", CancellationToken.None)).DirectValue);
            }
        }
    }

    [Fact]
    public async Task DemoPushUpdatesOnlySimulatedRecordsAndFailuresDoNotWrite()
    {
        var records = new DemoDnsRecords();
        var provider = new DemoDnsPushProvider("cloudflare", records);
        var exchange = await provider.ExchangeAsync("demo-code", "", "", CancellationToken.None);
        var change = new DnsRecordChange(DnsRecordChangeKind.Create, "TXT", "_dmarc.test.example", "v=DMARC1; p=none", null, "test.example");
        Assert.Equal(DnsPushOutcome.Pushed, (await provider.PushAsync(exchange.Session!, [change], CancellationToken.None)).Outcome);
        Assert.Equal(change.DesiredValue, records.Get("TXT", change.Name));
        var failed = change with { Name = "_dmarc.broken.example", ZoneName = "broken.example" };
        Assert.Equal(DnsPushOutcome.ProviderError, (await provider.PushAsync(exchange.Session!, [failed], CancellationToken.None)).Outcome);
        Assert.Null(records.Get("TXT", failed.Name));
        var other = new DemoDnsPushProvider("azure-dns", records);
        Assert.Equal(DnsPushOutcome.ProviderError, (await other.PushAsync(exchange.Session!, [change], CancellationToken.None)).Outcome);
        records.Clear();
        Assert.Null(records.Get("TXT", change.Name));
    }
}
