using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.Json;
using DotMarc.Data;
using DotMarc.Notifications;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.DnsPush;

/// <summary>Pushes a DNS record change to Cloudflare, authenticated via a fresh OAuth 2.0
/// Authorization Code + PKCE exchange each time - see the design spec's "Auth model" section for
/// why nothing about the end-user's push-time token is ever persisted. The app's own OAuth client
/// credentials (registered once per deployment with Cloudflare) are DB-backed
/// (CloudflareDnsSettings/ISecretStore), read fresh per call since they're admin-editable at
/// runtime. Endpoints confirmed against Cloudflare's own OIDC discovery document
/// (https://dash.cloudflare.com/.well-known/openid-configuration); the DNS API itself is
/// documented at https://developers.cloudflare.com/api/resources/dns/subresources/records/.</summary>
public sealed class CloudflareDnsPushProvider : IDnsPushProvider, IDkimProviderDiscovery
{
    private const string AuthorizationEndpoint = "https://dash.cloudflare.com/oauth2/auth";
    private const string TokenEndpoint = "https://dash.cloudflare.com/oauth2/token";
    private const string ApiBase = "https://api.cloudflare.com/client/v4";

    private readonly IDbContextFactory<DotMarcDbContext> _dbFactory;
    private readonly ISecretStore _secretStore;
    private readonly HttpClient _http;

    public CloudflareDnsPushProvider(IDbContextFactory<DotMarcDbContext> dbFactory, ISecretStore secretStore, HttpClient http)
    {
        _dbFactory = dbFactory;
        _secretStore = secretStore;
        _http = http;
    }

    public string ProviderKey => "cloudflare";

    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrEmpty(settings.ClientId) && settings.ClientSecretConfigured;
    }

    public Task<string> BuildAuthorizationUrlAsync(string state, string codeChallenge, string redirectUri, CancellationToken cancellationToken = default) =>
        BuildAuthorizationUrlAsync(state, codeChallenge, redirectUri, "zone.read dns.read dns.write", cancellationToken);

    public Task<string> BuildDkimDiscoveryAuthorizationUrlAsync(string state, string codeChallenge, string redirectUri, CancellationToken cancellationToken) =>
        BuildAuthorizationUrlAsync(state, codeChallenge, redirectUri, "zone.read dns.read", cancellationToken);

    private async Task<string> BuildAuthorizationUrlAsync(string state, string codeChallenge, string redirectUri, string scope, CancellationToken cancellationToken)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var query = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = settings.ClientId!,
            ["redirect_uri"] = redirectUri,
            // dns.write alone can create/update records once their ID is known, but two lookups
            // need separate read scopes first: resolving a domain name to its zone ID
            // (FindZoneIdAsync's GET /zones?name=...) needs zone.read, and finding an existing
            // record's ID before updating it (UpdateExistingRecordAsync's GET .../dns_records)
            // needs dns.read - confirmed live: zone.read alone fixed the zone lookup but the
            // record-merge path still failed the same way, on the existing-record lookup.
            ["scope"] = scope,
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };
        return AuthorizationEndpoint + "?" + string.Join('&', query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    /// <summary>Holds the access token between pushes. In memory only; never stored, logged or put in a message.</summary>
    private sealed record CloudflareSession(string AccessToken) : IDnsPushSession;

    public async Task<DnsPushSessionResult> ExchangeAsync(string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var clientSecret = await _secretStore.GetSecretAsync(CloudflareDnsSettings.SecretStoreKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(settings.ClientId) || string.IsNullOrEmpty(clientSecret))
        {
            return new DnsPushSessionResult(null, new DnsPushResult(DnsPushOutcome.ProviderError, "Cloudflare push is not configured for this deployment."));
        }

        var accessToken = await ExchangeCodeForTokenAsync(settings.ClientId, clientSecret, code, codeVerifier, redirectUri, cancellationToken).ConfigureAwait(false);
        return accessToken is null
            ? new DnsPushSessionResult(null, new DnsPushResult(DnsPushOutcome.ProviderError, "Cloudflare rejected the authorization code exchange."))
            : new DnsPushSessionResult(new CloudflareSession(accessToken), null);
    }

    public async Task<DnsPushResult> PushAsync(IDnsPushSession session, IReadOnlyList<DnsRecordChange> changes, CancellationToken cancellationToken)
    {
        if (session is not CloudflareSession cloudflareSession)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, "That sign-in is not a Cloudflare sign-in.");
        }

        foreach (var change in changes)
        {
            var result = await PushOneChangeAsync(change, cloudflareSession.AccessToken, cancellationToken).ConfigureAwait(false);
            if (result.Outcome != DnsPushOutcome.Pushed)
            {
                return result;
            }
        }

        return new DnsPushResult(DnsPushOutcome.Pushed, null);
    }

    public async Task<DkimProviderDiscoveryResult> DiscoverDkimAsync(
        IDnsPushSession session, string zoneName, string domainName, CancellationToken cancellationToken)
    {
        var records = new List<DkimProviderRecord>();
        if (session is not CloudflareSession cloudflareSession)
            return new(records, false, "That sign-in is not a Cloudflare sign-in.");
        if (!DkimProviderDiscovery.ZoneContainsDomain(zoneName, domainName))
            return new(records, false, "The selected zone does not contain this domain.");
        try
        {
            string? zoneId = null;
            var zonePageNumber = 1;
            int? zoneTotalPages = null;
            do
            {
                using var zoneRequest = new HttpRequestMessage(HttpMethod.Get,
                    $"{ApiBase}/zones?name={Uri.EscapeDataString(zoneName)}&per_page=50&page={zonePageNumber}");
                zoneRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cloudflareSession.AccessToken);
                using var zoneResponse = await _http.SendAsync(zoneRequest, cancellationToken).ConfigureAwait(false);
                if (!zoneResponse.IsSuccessStatusCode)
                    return new(records, false, $"Cloudflare rejected zone page {zonePageNumber} ({(int)zoneResponse.StatusCode}).");
                var zonePage = await zoneResponse.Content.ReadFromJsonAsync<DkimZonesPage>(cancellationToken: cancellationToken).ConfigureAwait(false);
                if (zonePage is not { Success: true, Result: not null, Info: not null }
                    || zonePage.Info.Page != zonePageNumber || zonePage.Info.TotalPages < 0
                    || (zonePage.Info.TotalPages == 0 && zonePage.Result.Count != 0)
                    || (zonePageNumber > 1 && zonePage.Info.TotalPages < zonePageNumber)
                    || (zoneTotalPages is not null && zoneTotalPages != zonePage.Info.TotalPages)
                    || zonePage.Result.Any(zone => zone is null || string.IsNullOrWhiteSpace(zone.Id) || string.IsNullOrWhiteSpace(zone.Name)))
                    return new(records, false, $"Cloudflare returned incomplete zone page {zonePageNumber}.");
                zoneTotalPages = zonePage.Info.TotalPages;
                foreach (var zone in zonePage.Result)
                {
                    if (!string.Equals(zone!.Name!.TrimEnd('.'), zoneName.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (zoneId is not null && zoneId != zone.Id)
                        return new(records, false, $"More than one accessible Cloudflare zone is named {zoneName}.");
                    zoneId = zone.Id;
                }
                zonePageNumber++;
            } while (zonePageNumber <= zoneTotalPages);
            if (zoneId is null)
                return new(records, false, $"Cloudflare zone {zoneName} is not accessible to this sign-in.");

            var page = 1;
            int? totalPages = null;
            do
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/zones/{Uri.EscapeDataString(zoneId)}/dns_records?per_page=1000&page={page}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cloudflareSession.AccessToken);
                using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return new(records, false, $"Cloudflare rejected record page {page} ({(int)response.StatusCode}).");
                var result = await response.Content.ReadFromJsonAsync<DkimRecordsPage>(cancellationToken: cancellationToken).ConfigureAwait(false);
                if (result is not { Success: true, Result: not null, Info: not null }
                    || result.Info.Page != page || result.Info.TotalPages < 0
                    || (result.Info.TotalPages == 0 && result.Result.Count != 0)
                    || (page > 1 && result.Info.TotalPages < page)
                    || (totalPages is not null && totalPages != result.Info.TotalPages)
                    || result.Result.Any(record => record is null || string.IsNullOrWhiteSpace(record.Name) || string.IsNullOrWhiteSpace(record.Type)))
                    return new(records, false, $"Cloudflare returned incomplete record page {page}.");
                totalPages = result.Info.TotalPages;
                foreach (var record in result.Result)
                    if (DkimProviderDiscovery.Match(domainName, record!.Name!, record.Type!) is { } match)
                        records.Add(match);
                page++;
            } while (page <= totalPages);
            return new(records.Distinct().ToList(), true, null);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new(records, false, $"Cloudflare record discovery failed: {exception.Message}");
        }
    }

    private sealed record DkimApiRecord([property: JsonPropertyName("name")] string? Name, [property: JsonPropertyName("type")] string? Type);
    private sealed record DkimZone([property: JsonPropertyName("id")] string? Id, [property: JsonPropertyName("name")] string? Name);
    private sealed record DkimZonesPage([property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("result")] List<DkimZone?>? Result,
        [property: JsonPropertyName("result_info")] MxPageInfo? Info);
    private sealed record DkimRecordsPage([property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("result")] List<DkimApiRecord?>? Result,
        [property: JsonPropertyName("result_info")] MxPageInfo? Info);

    private async Task<DnsPushResult> PushOneChangeAsync(DnsRecordChange change, string accessToken, CancellationToken cancellationToken)
    {
        var zoneName = change.ZoneName;
        var (zoneId, zoneErrorStatus) = await FindZoneIdAsync(zoneName, accessToken, cancellationToken).ConfigureAwait(false);
        if (zoneErrorStatus.HasValue)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Cloudflare rejected the zone lookup ({zoneErrorStatus}).");
        }
        if (zoneId is null)
        {
            return new DnsPushResult(DnsPushOutcome.ZoneNotFound, $"Couldn't find {zoneName} in the Cloudflare account you authorized.");
        }

        return change.Kind switch
        {
            DnsRecordChangeKind.Merge => await UpdateExistingRecordAsync(zoneId, accessToken, change, cancellationToken).ConfigureAwait(false),
            DnsRecordChangeKind.Replace => await ReplaceRecordAsync(zoneId, accessToken, change, cancellationToken).ConfigureAwait(false),
            DnsRecordChangeKind.ReplaceTxtValues => await ReplaceTxtValuesAsync(zoneId, accessToken, change, cancellationToken).ConfigureAwait(false),
            DnsRecordChangeKind.ReplaceMxRecords => await ReplaceMxRecordsAsync(zoneId, accessToken, change, cancellationToken).ConfigureAwait(false),
            _ => await CreateRecordAsync(zoneId, accessToken, change, cancellationToken).ConfigureAwait(false)
        };
    }

    private async Task<CloudflareDnsSettings> GetSettingsAsync(CancellationToken cancellationToken)
    {
        await using var context = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await CloudflareDnsSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string?> ExchangeCodeForTokenAsync(string clientId, string clientSecret, string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = redirectUri,
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["code_verifier"] = codeVerifier
            })
        };
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }
        var token = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken: cancellationToken).ConfigureAwait(false);
        return token?.AccessToken;
    }

    private async Task<(string? Id, int? ErrorStatusCode)> FindZoneIdAsync(string zoneName, string accessToken, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/zones?name={Uri.EscapeDataString(zoneName)}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return (null, (int)response.StatusCode);
        }
        var zones = await response.Content.ReadFromJsonAsync<ApiResponse<List<IdRecord>>>(cancellationToken: cancellationToken).ConfigureAwait(false);
        return (zones?.Result?.FirstOrDefault()?.Id, null);
    }

    private async Task<DnsPushResult> CreateRecordAsync(string zoneId, string accessToken, DnsRecordChange change, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/zones/{zoneId}/dns_records")
        {
            Content = JsonContent.Create(new DnsRecordPayload(change.RecordType, change.Name, BuildContent(change)))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? new DnsPushResult(DnsPushOutcome.Pushed, null)
            : new DnsPushResult(DnsPushOutcome.ProviderError, $"Cloudflare rejected the record push ({(int)response.StatusCode}).");
    }

    private async Task<DnsPushResult> UpdateExistingRecordAsync(string zoneId, string accessToken, DnsRecordChange change, CancellationToken cancellationToken)
    {
        using var findRequest = new HttpRequestMessage(HttpMethod.Get,
            $"{ApiBase}/zones/{zoneId}/dns_records?type={change.RecordType}&name={Uri.EscapeDataString(change.Name)}");
        findRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var findResponse = await _http.SendAsync(findRequest, cancellationToken).ConfigureAwait(false);
        if (!findResponse.IsSuccessStatusCode)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Cloudflare rejected the record lookup ({(int)findResponse.StatusCode}).");
        }
        var existing = await findResponse.Content.ReadFromJsonAsync<ApiResponse<List<IdRecord>>>(cancellationToken: cancellationToken).ConfigureAwait(false);
        var recordId = existing?.Result?.FirstOrDefault()?.Id;
        if (recordId is null)
        {
            return new DnsPushResult(DnsPushOutcome.ZoneNotFound, $"{change.Name} no longer exists at Cloudflare - it may have been removed since this page loaded.");
        }

        using var updateRequest = new HttpRequestMessage(HttpMethod.Put, $"{ApiBase}/zones/{zoneId}/dns_records/{recordId}")
        {
            Content = JsonContent.Create(new DnsRecordPayload(change.RecordType, change.Name, BuildContent(change)))
        };
        updateRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var updateResponse = await _http.SendAsync(updateRequest, cancellationToken).ConfigureAwait(false);
        return updateResponse.IsSuccessStatusCode
            ? new DnsPushResult(DnsPushOutcome.Pushed, null)
            : new DnsPushResult(DnsPushOutcome.ProviderError, $"Cloudflare rejected the record update ({(int)updateResponse.StatusCode}).");
    }

    /// <summary>Deletes whatever record of change.ExistingRecordType currently exists at
    /// change.Name, then creates a change.RecordType record with change.DesiredValue in its place.
    /// DNS doesn't allow a CNAME to coexist with any other record type at the same name, so this is
    /// the only way to convert a third-party CNAME delegation into a record dotMARC manages
    /// directly - there is no in-place "change the record type" operation. If the delete succeeds
    /// but the create then fails, the name is left with neither record; that failure is reported
    /// explicitly (by design - see the design spec's failure-handling decision) rather than
    /// attempting an automatic rollback.</summary>
    private async Task<DnsPushResult> ReplaceRecordAsync(string zoneId, string accessToken, DnsRecordChange change, CancellationToken cancellationToken)
    {
        var existingType = change.ExistingRecordType ?? change.RecordType;
        string? recordId;
        try
        {
            using var findRequest = new HttpRequestMessage(HttpMethod.Get,
                $"{ApiBase}/zones/{zoneId}/dns_records?type={Uri.EscapeDataString(existingType)}&name={Uri.EscapeDataString(change.Name)}");
            findRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var findResponse = await _http.SendAsync(findRequest, cancellationToken).ConfigureAwait(false);
            if (!findResponse.IsSuccessStatusCode)
            {
                return new DnsPushResult(DnsPushOutcome.ProviderError, $"Cloudflare rejected the record lookup ({(int)findResponse.StatusCode}) - nothing was changed.");
            }
            var existing = await findResponse.Content.ReadFromJsonAsync<ApiResponse<List<IdRecord>>>(cancellationToken: cancellationToken).ConfigureAwait(false);
            recordId = existing?.Result?.FirstOrDefault()?.Id;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Nothing has been changed yet at this point, so this is a plain, safe-to-retry
            // failure, not the "domain now has no record" case ReplaceFailedAfterDelete exists for.
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Couldn't reach Cloudflare to look up the existing {existingType} record: {ex.Message} - nothing was changed.");
        }

        if (recordId is null)
        {
            // Deliberately ProviderError, not ZoneNotFound - the zone WAS found; this specific
            // record just isn't there anymore (most likely removed since this page loaded, a
            // benign race a retry would clear). Reusing ZoneNotFound's "check the account you
            // authorized" message here would send the admin chasing a permissions problem that
            // doesn't exist.
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"The {existingType} record at {change.Name} no longer exists at Cloudflare - it may have been removed since this page loaded. Nothing was changed; try again.");
        }

        try
        {
            using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, $"{ApiBase}/zones/{zoneId}/dns_records/{recordId}");
            deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var deleteResponse = await _http.SendAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
            if (!deleteResponse.IsSuccessStatusCode)
            {
                return new DnsPushResult(DnsPushOutcome.ProviderError, $"Cloudflare rejected deleting the existing {existingType} record ({(int)deleteResponse.StatusCode}) - nothing was changed.");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Couldn't reach Cloudflare to delete the existing {existingType} record: {ex.Message} - nothing was changed.");
        }

        // The delete above succeeded - from here on, any failure means the name now has NO
        // record at all, which is why every remaining failure path returns
        // ReplaceFailedAfterDelete instead of the generic ProviderError.
        try
        {
            using var createRequest = new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/zones/{zoneId}/dns_records")
            {
                Content = JsonContent.Create(new DnsRecordPayload(change.RecordType, change.Name, BuildContent(change)))
            };
            createRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var createResponse = await _http.SendAsync(createRequest, cancellationToken).ConfigureAwait(false);
            return createResponse.IsSuccessStatusCode
                ? new DnsPushResult(DnsPushOutcome.Pushed, null)
                : new DnsPushResult(DnsPushOutcome.ReplaceFailedAfterDelete, $"The old {existingType} record at {change.Name} was deleted, but creating the new {change.RecordType} record failed ({(int)createResponse.StatusCode}) - this name now has no record and needs manual attention.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new DnsPushResult(DnsPushOutcome.ReplaceFailedAfterDelete, $"The old {existingType} record at {change.Name} was deleted, but Cloudflare couldn't be reached to create the new {change.RecordType} record: {ex.Message} - this name now has no record and needs manual attention.");
        }
    }

    /// <summary>Replaces only the given values among the TXT records at change.Name. The new record is created before
    /// the old ones are deleted, so the name is never left without its record; if a delete then fails, the name has two
    /// records, reported as LeftDuplicateRecord (SPF) or LeftDuplicateDmarcRecord (a _dmarc. name) so the person is told
    /// to remove the old one.</summary>
    private async Task<DnsPushResult> ReplaceTxtValuesAsync(string zoneId, string accessToken, DnsRecordChange change, CancellationToken cancellationToken)
    {
        List<RecordWithContent> existing;
        try
        {
            using var findRequest = new HttpRequestMessage(HttpMethod.Get, $"{ApiBase}/zones/{zoneId}/dns_records?type=TXT&name={Uri.EscapeDataString(change.Name)}");
            findRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            var findResponse = await _http.SendAsync(findRequest, cancellationToken).ConfigureAwait(false);
            if (!findResponse.IsSuccessStatusCode)
            {
                return new DnsPushResult(DnsPushOutcome.ProviderError, $"Cloudflare rejected the record lookup ({(int)findResponse.StatusCode}) - nothing was changed.");
            }

            existing = (await findResponse.Content.ReadFromJsonAsync<ApiResponse<List<RecordWithContent>>>(cancellationToken: cancellationToken).ConfigureAwait(false))?.Result ?? [];
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Couldn't reach Cloudflare to look up the TXT records at {change.Name}: {exception.Message} - nothing was changed.");
        }

        var plan = TxtValues.PlanReplace(existing, record => TxtValues.FromQuotedText(record.Content), change.ValuesToRemove ?? [], change.DesiredValue);
        if (plan.Problem is not null)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"{change.Name}: {plan.Problem}");
        }

        if (plan.AddNew)
        {
            try
            {
                var created = await CreateRecordAsync(zoneId, accessToken, change, cancellationToken).ConfigureAwait(false);
                if (created.Outcome != DnsPushOutcome.Pushed)
                {
                    return created;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                return new DnsPushResult(DnsPushOutcome.ProviderError, $"Couldn't reach Cloudflare to add the new record at {change.Name}: {exception.Message}. Check the zone: the record may or may not have been added.");
            }
        }

        foreach (var record in plan.Removed)
        {
            var oldValue = TxtValues.FromQuotedText(record.Content);
            try
            {
                using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, $"{ApiBase}/zones/{zoneId}/dns_records/{record.Id}");
                deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                var deleteResponse = await _http.SendAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
                if (!deleteResponse.IsSuccessStatusCode)
                {
                    return new DnsPushResult(DuplicateRecordOutcome(change.Name),
                        $"The new record was added at {change.Name}, but removing the old \"{oldValue}\" failed ({(int)deleteResponse.StatusCode}), so {DuplicateRecordEffect(change.Name)}");
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                return new DnsPushResult(DuplicateRecordOutcome(change.Name),
                    $"The new record was added at {change.Name}, but Cloudflare couldn't be reached to remove the old \"{oldValue}\" ({exception.Message}), so {DuplicateRecordEffect(change.Name)}");
            }
        }

        return new DnsPushResult(DnsPushOutcome.Pushed, null);
    }

    private async Task<DnsPushResult> ReplaceMxRecordsAsync(string zoneId, string accessToken, DnsRecordChange change, CancellationToken cancellationToken)
    {
        if (change.DesiredValues is null || DotMarc.Dns.MxRecord.Validate(change.DesiredValues) is not null)
            return new(DnsPushOutcome.ProviderError, "Invalid MX replacement. Nothing was changed.");
        var writing = false;
        try
        {
            var existing = new List<MxApiRecord>();
            int? expectedTotalPages = null;
            var page = 1;
            int totalPages;
            do
            {
                using var find = new HttpRequestMessage(HttpMethod.Get,
                    $"{ApiBase}/zones/{zoneId}/dns_records?type=MX&name={Uri.EscapeDataString(change.Name)}&per_page=100&page={page}");
                find.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                using var response = await _http.SendAsync(find, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return new(DnsPushOutcome.ProviderError, $"Cloudflare rejected the MX lookup ({(int)response.StatusCode}). Nothing was changed.");
                var result = await response.Content.ReadFromJsonAsync<MxListResponse>(cancellationToken: cancellationToken).ConfigureAwait(false);
                if (result is not { Success: true, Result: not null, Info: not null } || result.Info.Page != page
                    || result.Info.TotalPages < 0 || result.Info.TotalPages > 100
                    || result.Info.TotalPages == 0 && (page != 1 || result.Result.Count != 0)
                    || expectedTotalPages is not null && expectedTotalPages != result.Info.TotalPages
                    || result.Result.Any(record => record is null || string.IsNullOrWhiteSpace(record.Id)
                        || string.IsNullOrWhiteSpace(record.Content) || record.Priority is < 0 or > 65535 || record.Ttl < 1))
                    return new(DnsPushOutcome.ProviderError, "Cloudflare returned incomplete MX records. Nothing was changed.");
                existing.AddRange(result.Result);
                totalPages = result.Info.TotalPages;
                expectedTotalPages = totalPages;
                page++;
            } while (page <= totalPages);

            if (existing.Select(record => record.Id).Distinct(StringComparer.Ordinal).Count() != existing.Count)
                return new(DnsPushOutcome.ProviderError, "Cloudflare returned repeated MX records across pages. Nothing was changed; reopen the editor.");

            var live = existing.Select(record => $"{record.Priority} {record.Content}");
            if (DotMarc.Dns.MxRecord.Fingerprint(live) != DotMarc.Dns.MxRecord.Fingerprint(change.ValuesToRemove ?? []))
                return new(DnsPushOutcome.ProviderError, "MX records changed at Cloudflare. Nothing was changed; reopen the editor.");
            var desired = DotMarc.Dns.MxRecord.Normalize(change.DesiredValues);
            var removed = existing.Where(record => !desired.Contains(DotMarc.Dns.MxRecord.Parse($"{record.Priority} {record.Content}").Format())).ToList();
            var added = desired.Except(DotMarc.Dns.MxRecord.Normalize(live)).Select(DotMarc.Dns.MxRecord.Parse).ToList();
            using var batch = new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/zones/{zoneId}/dns_records/batch")
            {
                Content = JsonContent.Create(new
                {
                    deletes = removed.Select(record => new { id = record.Id }),
                    posts = added.Select(record => new { type = "MX", name = change.Name, content = record.Exchange, priority = record.Preference,
                        ttl = existing.FirstOrDefault()?.Ttl ?? 1 })
                })
            };
            batch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            writing = true;
            using var pushed = await _http.SendAsync(batch, cancellationToken).ConfigureAwait(false);
            var outcome = await pushed.Content.ReadFromJsonAsync<MxBatchResponse>(cancellationToken: cancellationToken).ConfigureAwait(false);
            return pushed.IsSuccessStatusCode && outcome?.Success == true
                ? new(DnsPushOutcome.Pushed, null)
                : new(DnsPushOutcome.ProviderError, $"Cloudflare rejected the MX batch ({(int)pushed.StatusCode}). Check current DNS before retrying.");
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException or FormatException)
        {
            return new(DnsPushOutcome.ProviderError, $"Cloudflare MX {(writing ? "push" : "lookup")} failed: {exception.Message}. "
                + (writing ? "The push outcome is unknown; check current DNS before retrying." : "Nothing was changed."));
        }
    }

    private sealed record MxApiRecord(
        [property: JsonPropertyName("id"), JsonRequired] string Id,
        [property: JsonPropertyName("content"), JsonRequired] string Content,
        [property: JsonPropertyName("priority"), JsonRequired] int Priority,
        [property: JsonPropertyName("ttl"), JsonRequired] int Ttl);
    private sealed record MxPageInfo(
        [property: JsonPropertyName("page"), JsonRequired] int Page,
        [property: JsonPropertyName("total_pages"), JsonRequired] int TotalPages);
    private sealed record MxListResponse(
        [property: JsonPropertyName("success")] bool Success,
        [property: JsonPropertyName("result")] List<MxApiRecord>? Result,
        [property: JsonPropertyName("result_info")] MxPageInfo? Info);
    private sealed record MxBatchResponse([property: JsonPropertyName("success")] bool Success);

    /// <summary>The outcome for a leftover old value: DMARC names start with _dmarc., everything else is SPF.</summary>
    private static DnsPushOutcome DuplicateRecordOutcome(string name) => DmarcRecordName.IsDmarcName(name)
        ? DnsPushOutcome.LeftDuplicateDmarcRecord
        : DnsPushOutcome.LeftDuplicateRecord;

    /// <summary>What a leftover old value means at this name, in the words for its record type (DMARC names start with _dmarc.).</summary>
    private static string DuplicateRecordEffect(string name) => DmarcRecordName.IsDmarcName(name)
        ? "the name now has more than one DMARC record, which receivers treat as none; delete the old one by hand."
        : "the name now has more than one SPF record. Remove the old one by hand.";

    /// <summary>Cloudflare's own API treats an unquoted TXT content value as non-conformant - it
    /// accepts it and normalizes on their side (functionally identical either way), but flags the
    /// record with a validation warning in their dashboard. Wrapping it here avoids that warning and
    /// matches Cloudflare's documented format. Every value this app pushes (DMARC/TLSRPT policy
    /// text, the MTA-STS asuid verification token) is plain text with no embedded quotes, so the
    /// escape only guards against a value that happens to contain one. CNAME (and any other
    /// non-TXT type) content is never zone-file text and must NOT be quoted.</summary>
    private static string BuildContent(DnsRecordChange change) =>
        string.Equals(change.RecordType, "TXT", StringComparison.OrdinalIgnoreCase)
            ? TxtValues.ToQuotedText(change.DesiredValue)
            : change.DesiredValue;

    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string? AccessToken);
    private sealed record ApiResponse<T>([property: JsonPropertyName("result")] T? Result);
    private sealed record IdRecord([property: JsonPropertyName("id")] string Id);
    private sealed record RecordWithContent([property: JsonPropertyName("id")] string Id, [property: JsonPropertyName("content")] string Content);
    private sealed record DnsRecordPayload(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("content")] string Content);
}
