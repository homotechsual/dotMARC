// test/DotMarc.Tests/Notifications/HaloPsaClientTests.cs
using System.Net;
using DotMarc.Notifications;
using DotMarc.Tests.Internal;
using Xunit;

namespace DotMarc.Tests.Notifications;

public sealed class HaloPsaClientTests
{
    private sealed class FixedSecretStore(string secret) : ISecretStore
    {
        public Task SetSecretAsync(string key, string value, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> GetSecretAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<string?>(secret);
    }

    private static HaloPsaSettings Settings => new()
    {
        AccountName = "contoso",
        AuthServerUrl = "https://contoso.halopsa.com/auth",
        ResourceServerUrl = "https://contoso.halopsa.com/api",
        ClientId = "client-id",
        TicketTypeId = 5,
        DefaultPriorityId = 2
    };

    private static (HaloPsaClient client, FakeHttpMessageHandler handler) CreateClient()
    {
        var handler = new FakeHttpMessageHandler();
        var http = new HttpClient(handler);
        var client = new HaloPsaClient(http, new FixedSecretStore("the-secret"), new HaloPsaTokenCache());
        return (client, handler);
    }

    [Fact]
    public async Task CreateTicketAsync_AcquiresATokenThenPostsTheTicket_AndReturnsTheNewTicketId()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242}""");

        var ticketId = await client.CreateTicketAsync(Settings, haloClientId: 7, "contoso.io", "MissedReport", "Missing report", "contoso.io has not sent a report.");

        Assert.Equal("4242", ticketId);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("https://contoso.halopsa.com/auth/token", handler.Requests[0].RequestUri!.ToString());
        Assert.Contains("Tickets", handler.Requests[1].RequestUri!.ToString());
        Assert.Equal("Bearer the-token", handler.Requests[1].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task TheTokenRequest_AsksOnlyForScopesHaloRecognises()
    {
        // Halo rejects the whole token request with invalid_scope if any one scope is unknown,
        // and read:teams is not a Halo scope - so that combination must never be sent again.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = """[{"id":1,"name":"Low"}]""";

        await client.ListPrioritiesAsync(Settings);

        var tokenRequestBody = System.Net.WebUtility.UrlDecode(handler.RequestBodies[0]);
        Assert.Contains("grant_type=client_credentials", tokenRequestBody);
        Assert.Contains("scope=edit:tickets read:tickets read:customers", tokenRequestBody);
        Assert.DoesNotContain("read:teams", tokenRequestBody);
    }

    [Fact]
    public async Task ARejectedApiCall_ThrowsWithHalosExplanationInTheMessage()
    {
        // A bare "400 Bad Request" doesn't say which field Halo objected to, so the error carries the
        // start of Halo's own answer.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"message":"priority_id 99 is not valid"}""");
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.BadRequest);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CreateTicketAsync(Settings, haloClientId: 7, "contoso.io", "MissedReport", "t", "m"));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Contains("400", exception.Message);
        Assert.Contains("Tickets", exception.Message);
        Assert.Contains("priority_id 99 is not valid", exception.Message);
    }

    [Fact]
    public async Task ARejectedApiCall_WithAnEmptyBody_StillReportsTheStatus()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("");
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.Forbidden);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CreateTicketAsync(Settings, 7, "contoso.io", "MissedReport", "t", "m"));

        Assert.Equal(HttpStatusCode.Forbidden, exception.StatusCode);
        Assert.Contains("403", exception.Message);
        Assert.DoesNotContain("Halo said", exception.Message);
    }

    [Fact]
    public async Task AForbiddenApiCall_SaysWhichScopeHaloGrantedTheToken()
    {
        // Halo answers a permission problem with an empty 403, so the granted scope is the only clue.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600,"scope":"edit:tickets read:tickets"}""");
        handler.ResponseBodies.Enqueue("");
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.Forbidden);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.ListClientsAsync(Settings));

        Assert.Contains("403", exception.Message);
        Assert.Contains("Scope granted to the token: edit:tickets read:tickets.", exception.Message);
    }

    [Fact]
    public async Task AForbiddenApiCall_WhenHaloReportsNoScope_SaysSo()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("");
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.Forbidden);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.ListClientsAsync(Settings));

        Assert.Contains("Scope granted to the token: not reported by Halo.", exception.Message);
    }

    [Fact]
    public async Task ARejectedTokenRequest_ThrowsWithHalosOAuthErrorInTheMessage()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"error":"invalid_scope","error_description":"The specified 'scope' parameter is not valid."}""");
        handler.StatusCodes.Enqueue(HttpStatusCode.BadRequest);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.ListPrioritiesAsync(Settings));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
        Assert.Contains("invalid_scope", exception.Message);
        Assert.Contains("The specified 'scope' parameter is not valid.", exception.Message);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ARejectedTokenRequest_WithNoOAuthBody_StillReportsTheStatusCode()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("not json");
        handler.StatusCodes.Enqueue(HttpStatusCode.BadGateway);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.ListPrioritiesAsync(Settings));

        Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
        Assert.Contains("502", exception.Message);
    }

    [Fact]
    public async Task CreateTicketAsync_ReusesTheCachedToken_WithinItsLifetime()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":1}""");
        handler.ResponseBodies.Enqueue("""{"id":2}""");

        await client.CreateTicketAsync(Settings, 7, "a.example", "MissedReport", "t", "m");
        await client.CreateTicketAsync(Settings, 7, "b.example", "MissedReport", "t", "m");

        // One token request, two ticket-creation requests - the second call reused the cached token.
        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(1, handler.Requests.Count(r => r.RequestUri!.ToString().EndsWith("/token")));
    }

    [Fact]
    public async Task CloseTicketAsync_ReadsTheTicketThenPostsAnArrayWithItsTypeClientAndTheClosedStatus()
    {
        // Halo answers "Record not found" to an update that lacks the ticket's type and client, so they
        // are read from the ticket itself. The agent is never sent: whoever holds the ticket keeps it.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242,"tickettype_id":23,"client_id":29,"agent_id":3}""");
        handler.ResponseBodies.Enqueue("{}");
        var settings = Settings;
        settings.ClosedStatusId = 9;

        await client.CloseTicketAsync(settings, "4242", "Resolved automatically by dotMARC.");

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[1].Method);
        Assert.Equal("https://contoso.halopsa.com/api/Tickets/4242", handler.Requests[1].RequestUri!.ToString());
        Assert.Equal(HttpMethod.Post, handler.Requests[2].Method);
        Assert.Equal("https://contoso.halopsa.com/api/Tickets", handler.Requests[2].RequestUri!.ToString());
        using var sent = System.Text.Json.JsonDocument.Parse(handler.RequestBodies[2]);
        var update = Assert.Single(sent.RootElement.EnumerateArray());
        Assert.Equal(4242, update.GetProperty("id").GetInt32());
        Assert.Equal(9, update.GetProperty("status_id").GetInt32());
        Assert.Equal(23, update.GetProperty("tickettype_id").GetInt32());
        Assert.Equal(29, update.GetProperty("client_id").GetInt32());
        Assert.False(update.TryGetProperty("agent_id", out _));
    }

    [Fact]
    public async Task CloseTicketAsync_WhenTheTicketHasNoTypeOrClient_SaysWhatHaloSent()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242}""");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.CloseTicketAsync(Settings, "4242", "note"));

        Assert.Contains("ticket type and client", exception.Message);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task CloseTicketAsync_WhenHaloRefusesBecauseNobodyIsAssigned_QuotesHalosReason()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242,"tickettype_id":23,"client_id":29}""");
        handler.ResponseBodies.Enqueue("\"Please assign this Ticket these before closing it.\"");
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.BadRequest);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CloseTicketAsync(Settings, "4242", "note"));

        Assert.Contains("Please assign this Ticket", exception.Message);
    }

    [Fact]
    public async Task ClearAsync_ForgetsCachedTokens_SoTheNextCallSignsInAgain()
    {
        // Halo can bake the API agent's permissions into a token, so after a role change the old token must go.
        var handler = new FakeHttpMessageHandler();
        var cache = new HaloPsaTokenCache();
        var client = new HaloPsaClient(new HttpClient(handler), new FixedSecretStore("the-secret"), cache);
        handler.ResponseBodies.Enqueue("""{"access_token":"old-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("[]");
        handler.ResponseBodies.Enqueue("[]");
        handler.ResponseBodies.Enqueue("""{"access_token":"new-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("[]");

        await client.ListStatusesAsync(Settings);
        await client.ListStatusesAsync(Settings);
        Assert.Equal(1, handler.Requests.Count(request => request.RequestUri!.ToString().EndsWith("/token")));

        var dropped = await cache.ClearAsync();
        await client.ListStatusesAsync(Settings);

        Assert.Equal(1, dropped);
        Assert.Equal(2, handler.Requests.Count(request => request.RequestUri!.ToString().EndsWith("/token")));
        Assert.Equal("Bearer new-token", handler.Requests[^1].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task ClearAsync_WithNothingCached_DropsNothing()
    {
        Assert.Equal(0, await new HaloPsaTokenCache().ClearAsync());
    }

    [Fact]
    public async Task GetTicketStatusAsync_ReadsTheStatusOfTheTicket()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242,"status_id":9,"summary":"x"}""");

        var statusId = await client.GetTicketStatusAsync(Settings, 4242);

        Assert.Equal(9, statusId);
        Assert.Equal("https://contoso.halopsa.com/api/Tickets/4242", handler.Requests[1].RequestUri!.ToString());
    }

    [Fact]
    public async Task GetTicketStatusAsync_WhenTheTicketHasNoStatus_SaysWhatHaloSent()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242}""");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.GetTicketStatusAsync(Settings, 4242));

        Assert.Contains("didn't include its status", exception.Message);
    }

    [Fact]
    public async Task CreateTicketAsync_AssignsTheConfiguredAgent()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242}""");
        var settings = Settings;
        settings.AssignedAgentId = 3;

        await client.CreateTicketAsync(settings, 7, "contoso.io", "MissedReport", "t", "m");

        using var sent = System.Text.Json.JsonDocument.Parse(handler.RequestBodies[1]);
        Assert.Equal(3, Assert.Single(sent.RootElement.EnumerateArray()).GetProperty("agent_id").GetInt32());
    }

    [Fact]
    public async Task CreateTicketAsync_UsesRuleOverridesAndFallsBackForOtherFields()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242}""");
        var settings = Settings;
        settings.TicketTypeId = 2;
        settings.DefaultPriorityId = 3;
        settings.AssignedAgentId = 4;

        await client.CreateTicketAsync(settings, 7, "contoso.io", "MissedReport", "t", "m",
            overrides: new DotMarc.Psa.HaloTicketOverrides { TicketTypeId = 9, AgentId = 10 });

        using var sent = System.Text.Json.JsonDocument.Parse(handler.RequestBodies[1]);
        var ticket = Assert.Single(sent.RootElement.EnumerateArray());
        Assert.Equal(9, ticket.GetProperty("tickettype_id").GetInt32());
        Assert.Equal(3, ticket.GetProperty("priority_id").GetInt32());
        Assert.Equal(10, ticket.GetProperty("agent_id").GetInt32());
    }

    [Fact]
    public async Task CreateTicketAsync_WithNoConfiguredAgent_LeavesAssignmentToHalo()
    {
        // No agent_id at all, so Halo's own routing (round robin, a rule, the type's default) decides.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242}""");

        await client.CreateTicketAsync(Settings, 7, "contoso.io", "MissedReport", "t", "m");

        using var sent = System.Text.Json.JsonDocument.Parse(handler.RequestBodies[1]);
        Assert.False(Assert.Single(sent.RootElement.EnumerateArray()).TryGetProperty("agent_id", out _));
    }

    [Fact]
    public async Task ListAgentsAsync_ReturnsEnabledAgentsByName_WithoutTheUnassignedAgent()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600,"scope":"edit:tickets read:tickets read:customers"}""");
        handler.ResponseBodies.Enqueue("""
            [{"id":1,"name":"Unassigned","isdisabled":false},
             {"id":5,"name":"zara","isdisabled":false},
             {"id":3,"name":"Mikey O'Toole","isdisabled":false},
             {"id":9,"name":"Left The Company","isdisabled":true}]
            """);

        var agents = await client.ListAgentsAsync(Settings);

        Assert.Equal(["Mikey O'Toole", "zara"], agents.Select(agent => agent.Name));
        Assert.Equal("https://contoso.halopsa.com/api/Agent", handler.Requests[1].RequestUri!.ToString());
    }

    [Fact]
    public async Task ListAgentsAsync_LogsHowManyAgentsHaloReturnedAndHowManyWereSelectable()
    {
        var logger = new CapturingLogger<HaloPsaClient>();
        var handler = new FakeHttpMessageHandler();
        var client = new HaloPsaClient(new HttpClient(handler), new FixedSecretStore("the-secret"), new HaloPsaTokenCache(), logger);
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""[{"id":1,"name":"Unassigned"},{"id":3,"name":"Mikey"},{"id":9,"name":"Gone","isdisabled":true}]""");

        await client.ListAgentsAsync(Settings);

        Assert.Contains("returned 3 agents, 1 of them", Assert.Single(logger.Messages));
    }

    private sealed class CapturingLogger<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Fact]
    public async Task ListAgentsAsync_SignsInLikeEveryOtherCall_BecauseHaloHasNoScopeForAgents()
    {
        // Halo rejects the whole token request over any scope it doesn't know, and it has no scope for
        // agents: what an API agent can list is down to its role. So no extra scope is ever asked for.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("[]");
        handler.ResponseBodies.Enqueue("[]");

        await client.ListAgentsAsync(Settings);
        await client.ListStatusesAsync(Settings);

        Assert.Single(handler.Requests, request => request.RequestUri!.ToString().EndsWith("/token"));
        Assert.Contains("scope=edit:tickets read:tickets read:customers", WebUtility.UrlDecode(handler.RequestBodies[0]));
        Assert.DoesNotContain("agents", WebUtility.UrlDecode(handler.RequestBodies[0]));
    }

    [Fact]
    public async Task ListAgentsAsync_WhenTheApiAgentMayNotViewAgents_SaysWhatHaloAnswered()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("");
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.Forbidden);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() => client.ListAgentsAsync(Settings));

        Assert.Equal(HttpStatusCode.Forbidden, exception.StatusCode);
        Assert.Contains("403", exception.Message);
        Assert.Contains("GET Agent", exception.Message);
    }

    [Fact]
    public async Task CreateTicketAsync_PostsAnArrayHoldingOneTicket()
    {
        // Halo refuses a bare object with "requires a JSON array".
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":4242}""");

        await client.CreateTicketAsync(Settings, haloClientId: 7, "contoso.io", "MissedReport", "Missing report", "m");

        using var sent = System.Text.Json.JsonDocument.Parse(handler.RequestBodies[1]);
        var ticket = Assert.Single(sent.RootElement.EnumerateArray());
        Assert.Equal("Missing report", ticket.GetProperty("summary").GetString());
        Assert.Equal(7, ticket.GetProperty("client_id").GetInt32());
        Assert.Equal(5, ticket.GetProperty("tickettype_id").GetInt32());
        Assert.Equal(2, ticket.GetProperty("priority_id").GetInt32());
    }

    [Fact]
    public async Task CreateTicketAsync_AcceptsTheCreatedTicketWrappedInAnArray()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""[{"id":4243,"summary":"x"}]""");

        var ticketId = await client.CreateTicketAsync(Settings, 7, "contoso.io", "MissedReport", "t", "m");

        Assert.Equal("4243", ticketId);
    }

    [Fact]
    public async Task CreateTicketAsync_WhenTheResponseHasNoId_SaysWhatHaloSent()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"summary":"x"}""");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            client.CreateTicketAsync(Settings, 7, "contoso.io", "MissedReport", "t", "m"));

        Assert.Contains("didn't include the ticket's id", exception.Message);
        Assert.Contains("\"summary\"", exception.Message);
    }

    [Fact]
    public async Task ListClientsAsync_ReturnsTheParsedClientList()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = """{"clients":[{"id":1,"name":"Client A"},{"id":2,"name":"Client B"}]}""";

        var clients = await client.ListClientsAsync(Settings);

        Assert.Equal(2, clients.Count);
        Assert.Contains(clients, c => c is { Id: 1, Name: "Client A" });
    }

    [Fact]
    public async Task ListClientsAsync_RequestsPagesUntilItHasRecordCountClients_EvenWhenHaloCapsThePageSize()
    {
        // Halo only returns one page of clients unless asked to paginate, and it can silently cap a page below
        // the page_size asked for (100 when 1000 was requested). So the page count can't be worked out from the
        // requested size: here Halo sends two clients a page, and all five must still arrive.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"record_count":5,"clients":[{"id":1,"name":"Client A"},{"id":2,"name":"Client B"}]}""");
        handler.ResponseBodies.Enqueue("""{"record_count":5,"clients":[{"id":3,"name":"Client C"},{"id":4,"name":"Client D"}]}""");
        handler.ResponseBodies.Enqueue("""{"record_count":5,"clients":[{"id":5,"name":"Client E"}]}""");

        var clients = await client.ListClientsAsync(Settings);

        Assert.Equal([1, 2, 3, 4, 5], clients.Select(c => c.Id));
        var pageRequests = handler.Requests.Skip(1).Select(request => request.RequestUri!.Query).ToList();
        Assert.Equal(3, pageRequests.Count);
        Assert.All(pageRequests, query => Assert.Contains("pageinate=true", query));
        Assert.Contains("page_no=1", pageRequests[0]);
        Assert.Contains("page_no=2", pageRequests[1]);
        Assert.Contains("page_no=3", pageRequests[2]);
    }

    [Fact]
    public async Task ListClientsAsync_ReturnsClientsInAlphabeticalOrder_IgnoringCase()
    {
        // Halo returns clients in id order across pages, which reads as random in a picker.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"record_count":3,"clients":[{"id":1,"name":"zeta Ltd"},{"id":2,"name":"Alpha"}]}""");
        handler.ResponseBodies.Enqueue("""{"record_count":3,"clients":[{"id":3,"name":"beta"}]}""");

        var clients = await client.ListClientsAsync(Settings);

        Assert.Equal(["Alpha", "beta", "zeta Ltd"], clients.Select(c => c.Name));
    }

    [Fact]
    public async Task ListTicketTypesAsync_ReturnsTicketTypesInAlphabeticalOrder()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = """[{"id":1,"name":"Incident"},{"id":2,"name":"alert"},{"id":3,"name":"Change"}]""";

        var ticketTypes = await client.ListTicketTypesAsync(Settings);

        Assert.Equal(["alert", "Change", "Incident"], ticketTypes.Select(t => t.Name));
    }

    [Fact]
    public async Task ListStatusesAsync_ReturnsStatusesInAlphabeticalOrder()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = """[{"id":1,"name":"New"},{"id":9,"name":"Closed"},{"id":2,"name":"In Progress"}]""";

        var statuses = await client.ListStatusesAsync(Settings);

        Assert.Equal(["Closed", "In Progress", "New"], statuses.Select(s => s.Name));
    }

    [Fact]
    public async Task ListClientsAsync_StopsAtAnEmptyPage_EvenIfRecordCountSaysThereAreMore()
    {
        // A record_count that overstates the total must not keep dotMARC requesting empty pages.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"record_count":5000,"clients":[{"id":1,"name":"Client A"}]}""");
        handler.ResponseBodies.Enqueue("""{"record_count":5000,"clients":[]}""");

        var clients = await client.ListClientsAsync(Settings);

        Assert.Single(clients);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ListPrioritiesAsync_ReturnsTheParsedPriorityList()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = """[{"id":1,"name":"Low"},{"id":2,"name":"High"}]""";

        var priorities = await client.ListPrioritiesAsync(Settings);

        Assert.Equal(2, priorities.Count);
        Assert.Contains(priorities, p => p is { Id: 1, Name: "Low" });
        Assert.Contains(priorities, p => p is { Id: 2, Name: "High" });
        Assert.Contains("Priority", handler.Requests[1].RequestUri!.ToString());
    }

    [Fact]
    public async Task ListPrioritiesAsync_AcceptsIdsWrittenAsNumbersStringsOrDecimals()
    {
        // GET /api/Priority returns its ids as strings, and Halo writes some ids as 3.0 elsewhere.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = """[{"id":"1","name":"Low"},{"id":"2.0","name":"Medium"},{"id":3.0,"name":"High"},{"id":4,"name":"Critical"}]""";

        var priorities = await client.ListPrioritiesAsync(Settings);

        Assert.Equal([1, 2, 3, 4], priorities.Select(p => p.Id));
        Assert.Equal(["Low", "Medium", "High", "Critical"], priorities.Select(p => p.Name));
    }

    [Fact]
    public async Task ListPrioritiesAsync_UsesPriorityIdRatherThanTheRowGuid_AndCollapsesTheSlaRows()
    {
        // The real shape of GET /api/Priority: one row per priority per SLA. Each row's "id" is a
        // GUID; the number a ticket's priority_id takes is "priorityid". Hidden rows aren't selectable.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = """
            [
              {"id":"c183eb27-0a8a-4380-59fa-08d5c0811dad","slaid":2,"priorityid":1,"name":"Urgent","fixtime":48.0,"ishidden":false,"colour":"#f44e3b"},
              {"id":"0d2f7a10-1111-4222-8333-444455556666","slaid":3,"priorityid":1,"name":"Urgent","fixtime":24.0,"ishidden":false},
              {"id":"9a9a9a9a-1111-4222-8333-444455556666","slaid":2,"priorityid":2,"name":"High","ishidden":false},
              {"id":"1b1b1b1b-1111-4222-8333-444455556666","slaid":3,"priorityid":2,"name":"High","ishidden":false},
              {"id":"7c7c7c7c-1111-4222-8333-444455556666","slaid":2,"priorityid":9,"name":"Retired","ishidden":true}
            ]
            """;

        var priorities = await client.ListPrioritiesAsync(Settings);

        Assert.Equal([1, 2], priorities.Select(p => p.Id));
        Assert.Equal(["Urgent", "High"], priorities.Select(p => p.Name));
    }

    [Theory]
    [InlineData("""[{"id":"abc-123","name":"Low"}]""")]
    [InlineData("""[{"id":"3.5","name":"Low"}]""")]
    [InlineData("""[{"id":"","name":"Low"}]""")]
    [InlineData("""[{"id":null,"name":"Low"}]""")]
    [InlineData("""[{"name":"Low"}]""")]
    public async Task ListPrioritiesAsync_WithNoUsablePriorityNumber_ThrowsShowingWhatHaloSent(string body)
    {
        // Refusing (rather than guessing) matters: a wrong id would later be sent back to Halo as a
        // ticket's priority. The message quotes the start of the response so the shape is visible.
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = body;

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.ListPrioritiesAsync(Settings));

        Assert.Contains("Priority", exception.Message);
        Assert.Contains("neither a priorityid nor a numeric id", exception.Message);
        Assert.Contains("It began:", exception.Message);
        Assert.Contains(body[..10], exception.Message);
    }

    [Fact]
    public async Task ListPrioritiesAsync_WithAnUnexpectedShape_ThrowsWithATruncatedSample()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"the-token","expires_in":3600}""");
        handler.ResponseBody = "{\"unexpected\":\"" + new string('x', 1000) + "\"}";

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => client.ListPrioritiesAsync(Settings));

        Assert.Contains("It began: {\"unexpected\":\"xxx", exception.Message);
        Assert.True(exception.Message.Length < 700, "the sample of the response should be truncated");
    }

    [Fact]
    public async Task DifferentSettings_WithDifferentClientIds_EachAcquireTheirOwnToken()
    {
        // A shared token cache, as HaloPsaClient normally gets via DI - this is what proves a
        // credential change (a different ClientId, here standing in for "the admin edited Alert
        // settings") isn't served the other credential's cached token.
        var handler = new FakeHttpMessageHandler();
        var sharedCache = new HaloPsaTokenCache();
        var client = new HaloPsaClient(new HttpClient(handler), new FixedSecretStore("the-secret"), sharedCache);

        var settingsA = new HaloPsaSettings { AccountName = "contoso", AuthServerUrl = "https://contoso.halopsa.com/auth", ResourceServerUrl = "https://contoso.halopsa.com/api", ClientId = "client-a", TicketTypeId = 5, DefaultPriorityId = 2 };
        var settingsB = new HaloPsaSettings { AccountName = "contoso", AuthServerUrl = "https://contoso.halopsa.com/auth", ResourceServerUrl = "https://contoso.halopsa.com/api", ClientId = "client-b", TicketTypeId = 5, DefaultPriorityId = 2 };

        handler.ResponseBodies.Enqueue("""{"access_token":"token-a","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":1}""");
        handler.ResponseBodies.Enqueue("""{"access_token":"token-b","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("""{"id":2}""");

        await client.CreateTicketAsync(settingsA, 7, "a.example", "MissedReport", "t", "m");
        await client.CreateTicketAsync(settingsB, 7, "b.example", "MissedReport", "t", "m");

        Assert.Equal(2, handler.Requests.Count(r => r.RequestUri!.ToString().EndsWith("/token")));
        Assert.Equal("Bearer token-a", handler.Requests[1].Headers.Authorization!.ToString());
        Assert.Equal("Bearer token-b", handler.Requests[3].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task A401Response_InvalidatesTheCachedTokenAndRetriesExactlyOnce_ThenSucceeds()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"stale-token","expires_in":3600}"""); // initial token
        handler.ResponseBodies.Enqueue("{}"); // rejected ticket call, body unused
        handler.ResponseBodies.Enqueue("""{"access_token":"fresh-token","expires_in":3600}"""); // refreshed token
        handler.ResponseBodies.Enqueue("[]"); // retried call succeeds
        handler.StatusCodes.Enqueue(HttpStatusCode.OK); // token
        handler.StatusCodes.Enqueue(HttpStatusCode.Unauthorized); // ticket call rejected
        handler.StatusCodes.Enqueue(HttpStatusCode.OK); // token refresh
        handler.StatusCodes.Enqueue(HttpStatusCode.OK); // ticket call retried

        await client.ListStatusesAsync(Settings);

        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(2, handler.Requests.Count(r => r.RequestUri!.ToString().EndsWith("/token")));
        Assert.Equal("Bearer stale-token", handler.Requests[1].Headers.Authorization!.ToString());
        Assert.Equal("Bearer fresh-token", handler.Requests[3].Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task APersistent401Response_RetriesOnlyOnce_ThenThrows_InsteadOfLoopingForever()
    {
        var (client, handler) = CreateClient();
        handler.ResponseBodies.Enqueue("""{"access_token":"token-1","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("{}");
        handler.ResponseBodies.Enqueue("""{"access_token":"token-2","expires_in":3600}""");
        handler.ResponseBodies.Enqueue("{}");
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.Unauthorized);
        handler.StatusCodes.Enqueue(HttpStatusCode.OK);
        handler.StatusCodes.Enqueue(HttpStatusCode.Unauthorized);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.CloseTicketAsync(Settings, "4242", "Resolved automatically by dotMARC."));

        // Exactly one retry: two token acquisitions, two ticket calls - never a third attempt.
        Assert.Equal(4, handler.Requests.Count);
    }
}
