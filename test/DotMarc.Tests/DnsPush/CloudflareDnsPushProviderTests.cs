using DotMarc.Data;
using DotMarc.DnsPush;
using DotMarc.Notifications;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DotMarc.Tests.DnsPush;

[Collection("Postgres")]
public sealed class CloudflareDnsPushProviderTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public CloudflareDnsPushProviderTests(PostgresContainerFixture fixture) => _fixture = fixture;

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

    private async Task<CloudflareDnsPushProvider> CreateProviderAsync(FakeHttpMessageHandler handler)
    {
        await using (var context = CreateContext())
        {
            (await context.CloudflareDnsSettings.SingleAsync()).ClientId = "client";
            await context.SaveChangesAsync();
        }

        var secrets = new FakeSecretStore();
        secrets.Secrets[CloudflareDnsSettings.SecretStoreKey] = "secret";
        return new CloudflareDnsPushProvider(new FakeDbContextFactory(_connectionString), secrets, new HttpClient(handler));
    }

    private sealed record ForeignSession : IDnsPushSession;

    [Fact]
    public async Task DiscoveryRequestsReadOnlyScopes()
    {
        var provider = await CreateProviderAsync(new FakeHttpMessageHandler());
        var url = await provider.BuildDkimDiscoveryAuthorizationUrlAsync("state", "challenge", "https://dotmarc.example/callback", default);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(url).Query);
        Assert.Equal("zone.read dns.read", query["scope"].ToString());
    }

    [Fact]
    public async Task DiscoveryFindsZoneOnLaterPage()
    {
        var handler = new FakeHttpMessageHandler();
        foreach (var body in new[]
        {
            """{"access_token":"token"}""",
            """{"success":true,"result":[],"result_info":{"page":1,"total_pages":2}}""",
            """{"success":true,"result":[{"id":"zone1","name":"example.com"}],"result_info":{"page":2,"total_pages":2}}""",
            """{"success":true,"result":[],"result_info":{"page":1,"total_pages":0}}"""
        }) handler.ResponseBodies.Enqueue(body);
        var provider = await CreateProviderAsync(handler);
        var session = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", default);
        var result = await provider.DiscoverDkimAsync(session.Session!, "example.com", "example.com", default);
        Assert.True(result.Complete, result.Error);
        Assert.Empty(result.Records);
        Assert.Contains("page=2", handler.Requests[2].RequestUri!.Query);
    }

    [Fact]
    public async Task DiscoveryReadsEveryPageAndKeepsOnlyDomainKeyRecords()
    {
        var handler = new FakeHttpMessageHandler();
        foreach (var body in new[]
        {
            """{"access_token":"token"}""", """{"success":true,"result":[{"id":"zone1","name":"example.com"}],"result_info":{"page":1,"total_pages":1}}""",
            """{"success":true,"result":[{"name":"s._domainkey.example.com","type":"TXT"},{"name":"s._domainkey.other.example.com","type":"TXT"}],"result_info":{"page":1,"total_pages":2}}""",
            """{"success":true,"result":[{"name":"next._domainkey.example.com","type":"CNAME"},{"name":"*._domainkey.example.com","type":"TXT"}],"result_info":{"page":2,"total_pages":2}}"""
        }) handler.ResponseBodies.Enqueue(body);
        var provider = await CreateProviderAsync(handler);
        var session = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", default);
        var result = await provider.DiscoverDkimAsync(session.Session!, "example.com", "example.com", default);
        Assert.True(result.Complete);
        Assert.Null(result.Error);
        Assert.Equal([new("s", "TXT"), new("next", "CNAME"), new("*", "TXT")], result.Records);
        Assert.Contains("page=2", handler.Requests.Last().RequestUri!.Query);
    }

    [Fact]
    public async Task DiscoverySurfacesIncompletePaginationWithoutDiscardingEvidence()
    {
        var handler = new FakeHttpMessageHandler();
        foreach (var body in new[]
        {
            """{"access_token":"token"}""", """{"success":true,"result":[{"id":"zone1","name":"example.com"}],"result_info":{"page":1,"total_pages":1}}""",
            """{"success":true,"result":[{"name":"s._domainkey.example.com","type":"TXT"}],"result_info":{"page":1,"total_pages":2}}""",
            """{"success":true,"result":[],"result_info":{"page":2}}"""
        }) handler.ResponseBodies.Enqueue(body);
        var provider = await CreateProviderAsync(handler);
        var session = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", default);
        var result = await provider.DiscoverDkimAsync(session.Session!, "example.com", "example.com", default);
        Assert.False(result.Complete);
        Assert.NotNull(result.Error);
        Assert.Equal([new("s", "TXT")], result.Records);
    }

    [Theory]
    [InlineData(false, true, DnsPushOutcome.Pushed)]
    [InlineData(true, true, DnsPushOutcome.ProviderError)]
    [InlineData(false, false, DnsPushOutcome.ProviderError)]
    public async Task MxReplacementChecksAllPagesAndBatchesTheSet(bool changed, bool success, DnsPushOutcome expected)
    {
        var handler = new FakeHttpMessageHandler();
        foreach (var body in new[]
        {
            """{"access_token":"token"}""", """{"result":[{"id":"zone1"}]}""",
            """{"success":true,"result":[{"id":"mx1","priority":10,"content":"mail.contoso.com","ttl":7200}],"result_info":{"page":1,"total_pages":2}}""",
            """{"success":true,"result":[{"id":"mx2","priority":20,"content":"backup.contoso.com","ttl":7200}],"result_info":{"page":2,"total_pages":2}}""",
            success ? """{"success":true}""" : """{"success":false}"""
        }) handler.ResponseBodies.Enqueue(body);
        var provider = await CreateProviderAsync(handler);
        var session = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", default);
        var change = new DnsRecordChange(DnsRecordChangeKind.ReplaceMxRecords, "MX", "contoso.com", "0 .", null, "contoso.com",
            ValuesToRemove: changed ? [] : ["10 mail.contoso.com.", "20 backup.contoso.com."], DesiredValues: ["0 ."]);
        var result = await provider.PushAsync(session.Session!, [change], default);
        Assert.Equal(expected, result.Outcome);
        if (changed) Assert.Equal(4, handler.Requests.Count);
        else
        {
            var batch = handler.Requests.Last();
            Assert.EndsWith("/dns_records/batch", batch.RequestUri!.AbsolutePath);
            var body = System.Text.Json.JsonDocument.Parse(handler.RequestBodies.Last()).RootElement;
            Assert.Equal(2, body.GetProperty("deletes").GetArrayLength());
            var record = Assert.Single(body.GetProperty("posts").EnumerateArray());
            Assert.Equal("MX", record.GetProperty("type").GetString());
            Assert.Equal(0, record.GetProperty("priority").GetInt32());
            Assert.Equal(".", record.GetProperty("content").GetString());
        }
    }

    [Theory]
    [InlineData("""{"success":true,"result":[]}""")]
    [InlineData("""{"success":true,"result":[],"result_info":{"page":1}}""")]
    [InlineData("""{"success":true,"result":[null],"result_info":{"page":1,"total_pages":1}}""")]
    [InlineData("""{"success":true,"result":[{"id":"mx1","content":null,"priority":0,"ttl":300}],"result_info":{"page":1,"total_pages":1}}""")]
    [InlineData("""{"success":true,"result":[{"id":"mx1","content":".","ttl":300}],"result_info":{"page":1,"total_pages":1}}""")]
    public async Task IncompleteMxLookupNeverWrites(string lookupResponse)
    {
        var handler = new FakeHttpMessageHandler();
        foreach (var body in new[] { """{"access_token":"token"}""", """{"result":[{"id":"zone1"}]}""", lookupResponse })
            handler.ResponseBodies.Enqueue(body);
        var provider = await CreateProviderAsync(handler);
        var session = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", default);
        var result = await provider.PushAsync(session.Session!,
            [new(DnsRecordChangeKind.ReplaceMxRecords, "MX", "contoso.com", "0 .", null, "contoso.com", ValuesToRemove: [], DesiredValues: ["0 ."])], default);
        Assert.Equal(DnsPushOutcome.ProviderError, result.Outcome);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task EmptyMxLookupAllowsCreatingFirstRecord(int totalPages)
    {
        var handler = new FakeHttpMessageHandler();
        foreach (var body in new[]
        {
            """{"access_token":"token"}""", """{"result":[{"id":"zone1"}]}""",
            System.Text.Json.JsonSerializer.Serialize(new { success = true, result = Array.Empty<object>(), result_info = new { page = 1, total_pages = totalPages } }),
            """{"success":true}"""
        }) handler.ResponseBodies.Enqueue(body);
        var provider = await CreateProviderAsync(handler);
        var session = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", default);
        var result = await provider.PushAsync(session.Session!,
            [new(DnsRecordChangeKind.ReplaceMxRecords, "MX", "contoso.com", "0 .", null, "contoso.com", ValuesToRemove: [], DesiredValues: ["0 ."])], default);
        Assert.Equal(DnsPushOutcome.Pushed, result.Outcome);
        var batch = System.Text.Json.JsonDocument.Parse(handler.RequestBodies.Last()).RootElement;
        Assert.Empty(batch.GetProperty("deletes").EnumerateArray());
        Assert.Single(batch.GetProperty("posts").EnumerateArray());
    }

    private static DnsRecordChange DmarcCreate(string zoneName) =>
        new(DnsRecordChangeKind.Create, "TXT", $"_dmarc.{zoneName}", "v=DMARC1; p=none", null, zoneName);

    [Fact]
    public async Task OneExchange_ServesPushesToSeveralZones_WithOneTokenRequest()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone1"}]}""");
        handler.ResponseBodies.Enqueue("{}");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone2"}]}""");
        handler.ResponseBodies.Enqueue("{}");
        var provider = await CreateProviderAsync(handler);

        var exchange = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", CancellationToken.None);
        var first = await provider.PushAsync(exchange.Session!, [DmarcCreate("contoso.com")], CancellationToken.None);
        var second = await provider.PushAsync(exchange.Session!, [DmarcCreate("fabrikam.com")], CancellationToken.None);

        Assert.Null(exchange.Failure);
        Assert.Equal(DnsPushOutcome.Pushed, first.Outcome);
        Assert.Equal(DnsPushOutcome.Pushed, second.Outcome);
        Assert.Single(handler.Requests, request => request.RequestUri!.Host == "dash.cloudflare.com");
        Assert.Equal(5, handler.Requests.Count);
        Assert.EndsWith("/zones/zone1/dns_records", handler.Requests[2].RequestUri!.AbsolutePath);
        Assert.EndsWith("/zones/zone2/dns_records", handler.Requests[4].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task APushToAZoneTheAccountDoesntHave_IsZoneNotFound_AndALaterPushToAnotherZoneStillWorks()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[]}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone2"}]}""");
        handler.ResponseBodies.Enqueue("{}");
        var provider = await CreateProviderAsync(handler);
        var exchange = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", CancellationToken.None);

        var missing = await provider.PushAsync(exchange.Session!, [DmarcCreate("missing.example")], CancellationToken.None);
        var present = await provider.PushAsync(exchange.Session!, [DmarcCreate("fabrikam.com")], CancellationToken.None);

        Assert.Equal(DnsPushOutcome.ZoneNotFound, missing.Outcome);
        Assert.Equal(DnsPushOutcome.Pushed, present.Outcome);
    }

    [Fact]
    public async Task OnePush_StillStopsAtItsFirstFailingChange()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[]}""");
        var provider = await CreateProviderAsync(handler);
        var exchange = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", CancellationToken.None);

        var result = await provider.PushAsync(exchange.Session!, [DmarcCreate("missing.example"), DmarcCreate("fabrikam.com")], CancellationToken.None);

        Assert.Equal(DnsPushOutcome.ZoneNotFound, result.Outcome);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task ARejectedAuthorizationCode_IsAFailureWithNoSession()
    {
        var handler = new FakeHttpMessageHandler();
        handler.StatusCodes.Enqueue(System.Net.HttpStatusCode.BadRequest);
        var provider = await CreateProviderAsync(handler);

        var exchange = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", CancellationToken.None);

        Assert.Null(exchange.Session);
        Assert.Equal(DnsPushOutcome.ProviderError, exchange.Failure!.Outcome);
        Assert.Contains("rejected the authorization code", exchange.Failure.DetailMessage);
    }

    [Fact]
    public async Task WhenCloudflarePushIsNotConfigured_ExchangeIsAFailure_AndNothingIsSent()
    {
        var handler = new FakeHttpMessageHandler();
        var provider = new CloudflareDnsPushProvider(new FakeDbContextFactory(_connectionString), new FakeSecretStore(), new HttpClient(handler));

        var exchange = await provider.ExchangeAsync("code", "verifier", "https://dotmarc.example/callback", CancellationToken.None);

        Assert.Null(exchange.Session);
        Assert.Contains("not configured", exchange.Failure!.DetailMessage);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ASessionFromAnotherProvider_IsRefused_AndNothingIsSent()
    {
        var handler = new FakeHttpMessageHandler();
        var provider = await CreateProviderAsync(handler);

        var result = await provider.PushAsync(new ForeignSession(), [DmarcCreate("contoso.com")], CancellationToken.None);

        Assert.Equal(DnsPushOutcome.ProviderError, result.Outcome);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ReplaceTxtValues_KeepsOtherValuesAtTheName()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone1"}]}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"r1","content":"\"google-site-verification=abc\""},{"id":"r2","content":"\"v=spf1 include:old.example ~all\""}]}""");
        handler.ResponseBodies.Enqueue("{}");
        handler.ResponseBodies.Enqueue("{}");
        var provider = await CreateProviderAsync(handler);
        var change = new DnsRecordChange(DnsRecordChangeKind.ReplaceTxtValues, "TXT", "contoso.com", "v=spf1 include:new.example ~all",
            "v=spf1 include:old.example ~all", "contoso.com", ValuesToRemove: ["v=spf1 include:old.example ~all"]);

        var result = await provider.ExchangeAndPushAsync("code", "verifier", "https://dotmarc.example/callback", [change], CancellationToken.None);

        Assert.Equal(DnsPushOutcome.Pushed, result.Outcome);
        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal(HttpMethod.Post, handler.Requests[3].Method);
        Assert.Contains("v=spf1 include:new.example ~all", handler.RequestBodies[3]);
        Assert.Equal(HttpMethod.Delete, handler.Requests[4].Method);
        Assert.EndsWith("/dns_records/r2", handler.Requests[4].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task ReplaceTxtValues_ChangesNothing_WhenTheOldValueIsGone()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone1"}]}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"r1","content":"\"v=spf1 -all\""}]}""");
        var provider = await CreateProviderAsync(handler);
        var change = new DnsRecordChange(DnsRecordChangeKind.ReplaceTxtValues, "TXT", "contoso.com", "v=spf1 ~all",
            "v=spf1 include:old.example ~all", "contoso.com", ValuesToRemove: ["v=spf1 include:old.example ~all"]);

        var result = await provider.ExchangeAndPushAsync("code", "verifier", "https://dotmarc.example/callback", [change], CancellationToken.None);

        Assert.Equal(DnsPushOutcome.ProviderError, result.Outcome);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ALongTxtValue_IsSentAsQuotedStrings()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone1"}]}""");
        handler.ResponseBodies.Enqueue("{}");
        var provider = await CreateProviderAsync(handler);
        var key = "v=DKIM1; k=rsa; p=" + new string('A', 300);
        var change = new DnsRecordChange(DnsRecordChangeKind.Create, "TXT", "google._domainkey.contoso.com", key, null, "contoso.com");

        await provider.ExchangeAndPushAsync("code", "verifier", "https://dotmarc.example/callback", [change], CancellationToken.None);

        Assert.Contains("\\u0022 \\u0022", handler.RequestBodies[2].Replace("\\\" \\\"", "\\u0022 \\u0022"));
    }

    [Fact]
    public async Task ReplaceTxtValues_ReportsTheDuplicate_WhenTheOldRecordCantBeDeleted()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone1"}]}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"r2","content":"\"v=spf1 include:old.example ~all \""}]}""");
        handler.ResponseBodies.Enqueue("{}");
        handler.ResponseBodies.Enqueue("{}");
        foreach (var status in new[] { System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.InternalServerError })
        {
            handler.StatusCodes.Enqueue(status);
        }

        var provider = await CreateProviderAsync(handler);
        var change = new DnsRecordChange(DnsRecordChangeKind.ReplaceTxtValues, "TXT", "contoso.com", "v=spf1 include:new.example ~all",
            "v=spf1 include:old.example ~all ", "contoso.com", ValuesToRemove: ["v=spf1 include:old.example ~all "]);

        var result = await provider.ExchangeAndPushAsync("code", "verifier", "https://dotmarc.example/callback", [change], CancellationToken.None);

        Assert.Equal(DnsPushOutcome.LeftDuplicateRecord, result.Outcome);
        Assert.Equal(HttpMethod.Delete, handler.Requests[4].Method);
    }

    [Fact]
    public async Task ReplaceTxtValues_NamesDmarcNotSpf_WhenTheOldDmarcRecordCantBeDeleted()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone1"}]}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"r2","content":"\"v=DMARC1; p=none\""}]}""");
        handler.ResponseBodies.Enqueue("{}");
        handler.ResponseBodies.Enqueue("{}");
        foreach (var status in new[] { System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.OK, System.Net.HttpStatusCode.InternalServerError })
        {
            handler.StatusCodes.Enqueue(status);
        }

        var provider = await CreateProviderAsync(handler);
        var change = new DnsRecordChange(DnsRecordChangeKind.ReplaceTxtValues, "TXT", "_dmarc.contoso.com", "v=DMARC1; p=reject",
            "v=DMARC1; p=none", "contoso.com", ValuesToRemove: ["v=DMARC1; p=none"]);

        var result = await provider.ExchangeAndPushAsync("code", "verifier", "https://dotmarc.example/callback", [change], CancellationToken.None);

        Assert.Equal(DnsPushOutcome.LeftDuplicateDmarcRecord, result.Outcome);
        Assert.Contains("more than one DMARC record, which receivers treat as none; delete the old one by hand", result.DetailMessage);
        Assert.DoesNotContain("SPF", result.DetailMessage);
    }

    [Fact]
    public async Task ReplaceTxtValues_RefusesToAddASecondSpfRecord()
    {
        var handler = new FakeHttpMessageHandler();
        handler.ResponseBodies.Enqueue("""{"access_token":"token"}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"zone1"}]}""");
        handler.ResponseBodies.Enqueue("""{"result":[{"id":"r9","content":"\"v=spf1 include:added-in-the-console.example ~all\""}]}""");
        var provider = await CreateProviderAsync(handler);
        var change = new DnsRecordChange(DnsRecordChangeKind.ReplaceTxtValues, "TXT", "contoso.com", "v=spf1 include:new.example ~all", null, "contoso.com", ValuesToRemove: []);

        var result = await provider.ExchangeAndPushAsync("code", "verifier", "https://dotmarc.example/callback", [change], CancellationToken.None);

        Assert.Equal(DnsPushOutcome.ProviderError, result.Outcome);
        Assert.Equal(3, handler.Requests.Count);
    }
}
