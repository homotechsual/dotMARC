using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.ResourceManager;
using Azure.ResourceManager.Dns;
using Azure.ResourceManager.Dns.Models;
using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Identity.Client;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DotMarc.DnsPush;

/// <summary>Pushes a DNS record change to Azure DNS via a delegated Entra ID authorization-code
/// exchange - the push only succeeds if the SIGNED-IN USER's own Azure RBAC grants them write
/// access on the target zone; dotMARC never holds a standing grant of its own. Same "nothing about
/// the end-user's push-time token is ever persisted" contract as CloudflareDnsPushProvider. The
/// app's own OAuth client credentials are DB-backed (AzureDnsSettings/ISecretStore), read fresh
/// per call.</summary>
public sealed class AzureDnsPushProvider : IDnsPushProvider, IDkimProviderDiscovery
{
    private const string Scope = "https://management.azure.com/user_impersonation";

    private readonly IDbContextFactory<DotMarcDbContext> _dbFactory;
    private readonly ISecretStore _secretStore;

    public AzureDnsPushProvider(IDbContextFactory<DotMarcDbContext> dbFactory, ISecretStore secretStore)
    {
        _dbFactory = dbFactory;
        _secretStore = secretStore;
    }

    public string ProviderKey => "azure-dns";

    public async Task<bool> IsConfiguredAsync(CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        return !string.IsNullOrEmpty(settings.ClientId) && settings.ClientSecretConfigured;
    }

    public async Task<string> BuildAuthorizationUrlAsync(string state, string codeChallenge, string redirectUri, CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var query = new Dictionary<string, string>
        {
            ["client_id"] = settings.ClientId!,
            ["response_type"] = "code",
            ["redirect_uri"] = redirectUri,
            ["response_mode"] = "query",
            ["scope"] = $"{Scope} openid",
            // Without this, a browser with an active Microsoft session silently reuses it - the
            // signed-in user could push to the wrong tenant/subscription without ever being asked
            // which account this push should run as.
            ["prompt"] = "select_account",
            ["state"] = state,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256"
        };
        // This is a cross-tenant delegation flow by design (see the class doc comment) - a
        // tenant-specific authority here would reject any account outside dotMARC's own tenant
        // with AADSTS50020, exactly the "wrong endpoint" case Microsoft's own troubleshooting
        // docs describe. "organizations" (not "common") since the requested scope is
        // management.azure.com, which personal Microsoft accounts can never hold anyway.
        return "https://login.microsoftonline.com/organizations/oauth2/v2.0/authorize?" +
            string.Join('&', query.Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value)}"));
    }

    public Task<string> BuildDkimDiscoveryAuthorizationUrlAsync(string state, string codeChallenge, string redirectUri, CancellationToken cancellationToken) =>
        BuildAuthorizationUrlAsync(state, codeChallenge, redirectUri, cancellationToken);

    /// <summary>Holds the Azure Resource Manager client built from the signed-in user's token between pushes. In memory only; never stored,
    /// logged or put in a message.</summary>
    private sealed record AzureSession(ArmClient ArmClient, HttpPipeline PermissionsPipeline) : IDnsPushSession;

    public async Task<DnsPushSessionResult> ExchangeAsync(string code, string codeVerifier, string redirectUri, CancellationToken cancellationToken)
    {
        var settings = await GetSettingsAsync(cancellationToken).ConfigureAwait(false);
        var clientSecret = await _secretStore.GetSecretAsync(AzureDnsSettings.SecretStoreKey, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(settings.ClientId) || string.IsNullOrEmpty(clientSecret))
        {
            return new DnsPushSessionResult(null, new DnsPushResult(DnsPushOutcome.ProviderError, "Azure DNS push is not configured for this deployment."));
        }

        // Must match BuildAuthorizationUrlAsync's authority exactly (MSAL requires the same
        // cloud/host between the authorize request and the confidential client's own authority) -
        // "organizations" so the incoming auth code can be redeemed regardless of which tenant the
        // user actually signed in to.
        var confidentialClient = ConfidentialClientApplicationBuilder.Create(settings.ClientId)
            .WithClientSecret(clientSecret)
            .WithAuthority("https://login.microsoftonline.com/organizations")
            .WithRedirectUri(redirectUri)
            .Build();

        AuthenticationResult authResult;
        try
        {
            authResult = await confidentialClient
                .AcquireTokenByAuthorizationCode([Scope], code)
                .WithPkceCodeVerifier(codeVerifier)
                .ExecuteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (MsalException ex)
        {
            return new DnsPushSessionResult(null, new DnsPushResult(DnsPushOutcome.ProviderError, $"Azure rejected the authorization code exchange: {ex.Message}"));
        }

        var credential = new FixedTokenCredential(authResult.AccessToken, authResult.ExpiresOn);
        var pipeline = HttpPipelineBuilder.Build(new ArmClientOptions(),
            new BearerTokenAuthenticationPolicy(credential, "https://management.azure.com/.default"));
        return new DnsPushSessionResult(new AzureSession(new ArmClient(credential), pipeline), null);
    }

    public async Task<DnsPushResult> PushAsync(IDnsPushSession session, IReadOnlyList<DnsRecordChange> changes, CancellationToken cancellationToken)
    {
        if (session is not AzureSession azureSession)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, "That sign-in is not an Azure sign-in.");
        }

        return await PushChangesAsync(azureSession.ArmClient, azureSession.PermissionsPipeline, changes, cancellationToken).ConfigureAwait(false);
    }

    public Task<DkimProviderDiscoveryResult> DiscoverDkimAsync(
        IDnsPushSession session, string zoneName, string domainName, CancellationToken cancellationToken) =>
        session is AzureSession azureSession
            ? DiscoverDkimAsync(azureSession.ArmClient, zoneName, domainName, cancellationToken)
            : Task.FromResult(new DkimProviderDiscoveryResult([], false, "That sign-in is not an Azure sign-in."));

    internal static async Task<DkimProviderDiscoveryResult> DiscoverDkimAsync(
        ArmClient armClient, string zoneName, string domainName, CancellationToken cancellationToken)
    {
        var records = new List<DkimProviderRecord>();
        if (!DkimProviderDiscovery.ZoneContainsDomain(zoneName, domainName))
            return new(records, false, "The selected zone does not contain this domain.");
        try
        {
            DnsZoneResource? match = null;
            var subscriptionPages = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var subscriptions in armClient.GetSubscriptions().GetAllAsync(cancellationToken).AsPages().ConfigureAwait(false))
            {
                foreach (var subscription in subscriptions.Values)
                {
                    var zonePages = new HashSet<string>(StringComparer.Ordinal);
                    await foreach (var zones in subscription.GetDnsZonesAsync(cancellationToken: cancellationToken).AsPages().ConfigureAwait(false))
                    {
                        foreach (var zone in zones.Values)
                        {
                            if (!string.Equals(zone.Data.Name, zoneName, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (match is not null && match.Id != zone.Id)
                                return new(records, false, $"More than one accessible Azure DNS zone is named {zoneName}.");
                            match = zone;
                        }
                        if (!ValidDiscoveryContinuation(zones.ContinuationToken, zonePages))
                            return new(records, false, "Azure returned an invalid or repeated zone page.");
                    }
                }
                if (!ValidDiscoveryContinuation(subscriptions.ContinuationToken, subscriptionPages))
                    return new(records, false, "Azure returned an invalid or repeated subscription page.");
            }
            if (match is null)
                return new(records, false, $"Azure DNS zone {zoneName} was not found in the accessible subscriptions.");

            var txtPages = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var page in match.GetDnsTxtRecords().GetAllAsync(cancellationToken: cancellationToken).AsPages().ConfigureAwait(false))
            {
                foreach (var record in page.Values)
                {
                    if (string.IsNullOrWhiteSpace(record.Data.Name))
                        return new(records, false, "Azure returned a TXT record without a name.");
                    if (DkimProviderDiscovery.Match(domainName, $"{record.Data.Name}.{zoneName.TrimEnd('.')}", "TXT") is { } selector)
                        records.Add(selector);
                }
                if (!ValidDiscoveryContinuation(page.ContinuationToken, txtPages))
                    return new(records, false, "Azure returned an invalid or repeated TXT record page.");
            }
            var cnamePages = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var page in match.GetDnsCnameRecords().GetAllAsync(cancellationToken: cancellationToken).AsPages().ConfigureAwait(false))
            {
                foreach (var record in page.Values)
                {
                    if (string.IsNullOrWhiteSpace(record.Data.Name))
                        return new(records, false, "Azure returned a CNAME record without a name.");
                    if (DkimProviderDiscovery.Match(domainName, $"{record.Data.Name}.{zoneName.TrimEnd('.')}", "CNAME") is { } selector)
                        records.Add(selector);
                }
                if (!ValidDiscoveryContinuation(page.ContinuationToken, cnamePages))
                    return new(records, false, "Azure returned an invalid or repeated CNAME record page.");
            }

            return new(records.Distinct().ToList(), true, null);
        }
        catch (RequestFailedException exception)
        {
            return new(records, false, $"Azure DNS discovery could not list all subscriptions, zones or records (HTTP {exception.Status}).");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(records, false, "Azure DNS discovery timed out before the inventory was complete.");
        }
    }

    private static bool ValidDiscoveryContinuation(string? token, HashSet<string> visited) =>
        token is null || Uri.TryCreate(token, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("management.azure.com", StringComparison.OrdinalIgnoreCase)
            && uri.IsDefaultPort && uri.UserInfo.Length == 0 && visited.Add(token);

    internal static async Task<DnsPushResult> PushChangesAsync(ArmClient armClient, HttpPipeline permissionsPipeline,
        IReadOnlyList<DnsRecordChange> changes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var zones = new Dictionary<string, DnsZoneResource>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in changes.GroupBy(change => change.ZoneName, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var lookup = await FindZoneAsync(armClient, group.Key, cancellationToken).ConfigureAwait(false);
            if (lookup.Failure is { } failure) return failure;
            if (lookup.Zone is not { } zone) throw new InvalidOperationException("Successful Azure zone discovery returned no zone.");
            var preflight = await CheckPermissionsAsync(permissionsPipeline, zone, group.ToList(), cancellationToken).ConfigureAwait(false);
            if (preflight is not null) return preflight;
            zones.Add(group.Key, zone);
        }

        foreach (var change in changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await PushRecordAsync(zones[change.ZoneName], change.ZoneName, change, cancellationToken).ConfigureAwait(false);
            if (result.Outcome != DnsPushOutcome.Pushed)
            {
                return result;
            }
        }

        return new DnsPushResult(DnsPushOutcome.Pushed, null);
    }

    private async Task<AzureDnsSettings> GetSettingsAsync(CancellationToken cancellationToken)
    {
        await using var context = await _dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await AzureDnsSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(DnsZoneResource? Zone, DnsPushResult? Failure)> FindZoneAsync(ArmClient armClient, string zoneName, CancellationToken cancellationToken)
    {
        DnsZoneResource? match = null;
        var inaccessible = new List<string>();
        var subscriptions = 0;
        try
        {
            await foreach (var subscription in armClient.GetSubscriptions().GetAllAsync(cancellationToken).ConfigureAwait(false))
            {
                subscriptions++;
                try
                {
                    await foreach (var candidate in subscription.GetDnsZonesAsync(cancellationToken: cancellationToken).ConfigureAwait(false))
                    {
                        if (!string.Equals(candidate.Data.Name, zoneName, StringComparison.OrdinalIgnoreCase)) continue;
                        if (match is not null && match.Id != candidate.Id)
                            return (null, new(DnsPushOutcome.ProviderError,
                                $"More than one accessible Azure DNS zone is named {zoneName}. dotMARC cannot safely choose between them. Nothing was changed; use the Azure portal for this zone."));
                        match = candidate;
                    }
                }
                catch (RequestFailedException ex) when (ex.Status == 403)
                {
                    inaccessible.Add(subscription.Id.SubscriptionId!);
                }
            }
        }
        catch (RequestFailedException ex)
        {
            return (null, AzureFailure(ex, $"discovering Azure subscriptions and DNS zones for {zoneName}"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, new(DnsPushOutcome.ProviderError, $"Azure DNS discovery for {zoneName} timed out. Nothing was changed; authorize a fresh review and try again."));
        }
        if (match is not null) return (match, null);
        if (inaccessible.Count > 0)
            return (null, new(DnsPushOutcome.ProviderError,
                $"Could not establish whether Azure DNS zone {zoneName} exists: DNS zone listing was denied in subscription(s) {string.Join(", ", inaccessible)}. Grant zone-discovery access in the intended subscription and authorize again. Nothing was changed."));
        return (null, new(DnsPushOutcome.ZoneNotFound, subscriptions == 0
            ? $"No subscriptions are visible to this Azure sign-in. Check the selected account, tenant and subscription access. Nothing was changed."
            : $"Azure DNS zone {zoneName} was not found in {subscriptions} visible subscription(s). Check the selected account and tenant; one sign-in does not cover every customer tenant. Nothing was changed."));
    }

    private static async Task<DnsPushResult?> CheckPermissionsAsync(HttpPipeline pipeline, DnsZoneResource zone,
        IReadOnlyList<DnsRecordChange> changes, CancellationToken cancellationToken)
    {
        var permissions = new List<(string[] Actions, string[] NotActions)>();
        var endpoint = new Uri($"https://management.azure.com{zone.Id}/providers/Microsoft.Authorization/permissions?api-version=2022-04-01");
        try
        {
            Uri? next = endpoint;
            var visited = new HashSet<Uri>();
            while (next is not null)
            {
                if (next.Scheme != Uri.UriSchemeHttps || next.Host != endpoint.Host || !next.IsDefaultPort || !visited.Add(next))
                    return new(DnsPushOutcome.ProviderError, $"Azure returned an invalid permissions page for zone {zone.Data.Name}. Nothing was changed.");
                using var message = pipeline.CreateMessage();
                message.Request.Method = RequestMethod.Get;
                message.Request.Uri.Reset(next);
                await pipeline.SendAsync(message, cancellationToken).ConfigureAwait(false);
                if (message.Response.Status >= 400)
                    return AzureFailure(new RequestFailedException(message.Response.Status, "Permission lookup failed."), $"checking permissions on Azure DNS zone {zone.Data.Name}");
                if (message.Response.ContentStream is not { } stream)
                    return new(DnsPushOutcome.ProviderError, $"Azure returned no permissions for zone {zone.Data.Name}. Nothing was changed.");
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("value", out var values) || values.ValueKind != JsonValueKind.Array)
                    return new(DnsPushOutcome.ProviderError, $"Azure returned an invalid permissions response for zone {zone.Data.Name}. Nothing was changed.");
                foreach (var value in values.EnumerateArray())
                    permissions.Add((ReadActions(value, "actions"), ReadActions(value, "notActions")));
                next = null;
                if (document.RootElement.TryGetProperty("nextLink", out var link) && link.ValueKind != JsonValueKind.Null)
                {
                    if (link.ValueKind != JsonValueKind.String) throw new JsonException("Invalid permissions nextLink.");
                    if (!string.IsNullOrEmpty(link.GetString()) && !Uri.TryCreate(link.GetString(), UriKind.Absolute, out next))
                        throw new JsonException("Invalid permissions nextLink.");
                }
            }
        }
        catch (RequestFailedException ex)
        {
            return AzureFailure(ex, $"checking permissions on Azure DNS zone {zone.Data.Name}");
        }
        catch (JsonException)
        {
            return new(DnsPushOutcome.ProviderError, $"Azure returned unreadable permissions for zone {zone.Data.Name}. Nothing was changed.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(DnsPushOutcome.ProviderError, $"Checking Azure permissions on zone {zone.Data.Name} timed out. Nothing was changed; authorize a fresh review and try again.");
        }
        var required = changes.SelectMany(RequiredActions).Distinct(StringComparer.OrdinalIgnoreCase);
        var missing = required.Where(action => !permissions.Any(permission => AllowsAction(permission.Actions, permission.NotActions, action))).ToList();
        return missing.Count == 0 ? null : new(DnsPushOutcome.ProviderError,
            $"The signed-in Azure account lacks zone-level permission(s) on {zone.Data.Name}: {string.Join(", ", missing)}. Grant DNS Zone Contributor or an equivalent custom role at this zone or a parent scope, then authorize again. OAuth consent does not grant Azure roles. Nothing was changed.");
    }

    private static string[] ReadActions(JsonElement permission, string name)
    {
        if (permission.ValueKind != JsonValueKind.Object) throw new JsonException("Invalid permission entry.");
        if (!permission.TryGetProperty(name, out var values)) return [];
        if (values.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid permission actions.");
        return values.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
            ? value.GetString()! : throw new JsonException("Invalid permission action.")).ToArray();
    }

    private static IEnumerable<string> RequiredActions(DnsRecordChange change)
    {
        yield return $"Microsoft.Network/dnsZones/{change.RecordType}/read";
        yield return $"Microsoft.Network/dnsZones/{change.RecordType}/write";
        if (change.Kind == DnsRecordChangeKind.Replace)
        {
            yield return $"Microsoft.Network/dnsZones/{change.ExistingRecordType ?? change.RecordType}/read";
            yield return $"Microsoft.Network/dnsZones/{change.ExistingRecordType ?? change.RecordType}/delete";
        }
    }

    internal static bool AllowsAction(IEnumerable<string> actions, IEnumerable<string> notActions, string required) =>
        actions.Any(pattern => MatchesAction(pattern, required)) && !notActions.Any(pattern => MatchesAction(pattern, required));

    private static bool MatchesAction(string pattern, string required) =>
        Regex.IsMatch(required, $"\\A{Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal)}\\z",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static DnsPushResult AzureFailure(RequestFailedException exception, string operation) =>
        new(DnsPushOutcome.ProviderError, exception.Status switch
        {
            401 => $"Azure rejected the sign-in while {operation}. The token may have expired or belongs to the wrong tenant. Nothing was changed; authorize again.",
            403 => $"Azure denied access while {operation}. Check the signed-in account's Azure RBAC permissions; OAuth consent does not grant Azure roles. Nothing was changed.",
            429 => $"Azure rate-limited the request while {operation}. Nothing was changed by this check; wait and authorize a fresh review.",
            _ => $"Azure failed while {operation} (HTTP {exception.Status}). Nothing was changed by this check; authorize a fresh review and try again."
        });

    private static async Task<DnsPushResult> PushRecordAsync(DnsZoneResource zone, string zoneName, DnsRecordChange change, CancellationToken cancellationToken)
    {
        // "mta-sts.contoso.co.uk" under zone "contoso.co.uk" -> relative record name "mta-sts".
        var relativeName = RelativeName(change.Name, zoneName);

        if (change.Kind == DnsRecordChangeKind.Replace)
        {
            return await ReplaceRecordAsync(zone, relativeName, change, cancellationToken).ConfigureAwait(false);
        }

        if (change.Kind == DnsRecordChangeKind.ReplaceTxtValues)
        {
            return await ReplaceTxtValuesAsync(zone, relativeName, change, cancellationToken).ConfigureAwait(false);
        }
        if (change.Kind == DnsRecordChangeKind.ReplaceMxRecords)
        {
            return await ReplaceMxRecordsAsync(zone, relativeName, change, cancellationToken).ConfigureAwait(false);
        }

        try
        {
            if (string.Equals(change.RecordType, "CNAME", StringComparison.OrdinalIgnoreCase))
            {
                var cnameRecords = zone.GetDnsCnameRecords();
                if (change.Kind == DnsRecordChangeKind.Create
                    && (await cnameRecords.ExistsAsync(relativeName, cancellationToken).ConfigureAwait(false)).Value)
                {
                    return new DnsPushResult(DnsPushOutcome.ProviderError,
                        $"A DNS record already exists at {change.Name} - remove it or update it manually rather than risk overwriting it.");
                }

                var data = new DnsCnameRecordData { TtlInSeconds = 3600, Cname = change.DesiredValue };
                await cnameRecords.CreateOrUpdateAsync(WaitUntil.Completed, relativeName, data, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var txtRecords = zone.GetDnsTxtRecords();
                if (change.Kind == DnsRecordChangeKind.Create
                    && (await txtRecords.ExistsAsync(relativeName, cancellationToken).ConfigureAwait(false)).Value)
                {
                    return new DnsPushResult(DnsPushOutcome.ProviderError,
                        $"A DNS record already exists at {change.Name} - remove it or update it manually rather than risk overwriting it.");
                }

                var data = new DnsTxtRecordData { TtlInSeconds = 3600 };
                data.DnsTxtRecords.Add(ToTxtRecordInfo(change.DesiredValue));
                await txtRecords.CreateOrUpdateAsync(WaitUntil.Completed, relativeName, data, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RequestFailedException ex)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Azure rejected the record push: {ex.Message}");
        }

        return new DnsPushResult(DnsPushOutcome.Pushed, null);
    }

    /// <summary>Deletes whatever record of change.ExistingRecordType currently exists at
    /// relativeName, then creates a change.RecordType record with change.DesiredValue in its
    /// place. DNS doesn't allow a CNAME to coexist with any other record type at the same name, so
    /// this is the only way to convert a third-party CNAME delegation into a record dotMARC
    /// manages directly. If the delete succeeds but the create then fails, the name is left with
    /// neither record; that failure is reported explicitly rather than attempting an automatic
    /// rollback (see the design spec's failure-handling decision).</summary>
    private static async Task<DnsPushResult> ReplaceRecordAsync(DnsZoneResource zone, string relativeName, DnsRecordChange change, CancellationToken cancellationToken)
    {
        var existingType = change.ExistingRecordType ?? change.RecordType;

        // Only these two conversions are ever built (a third party's CNAME delegation replaced by a TXT record, and a
        // DKIM selector switching between a CNAME and a TXT key), so anything else fails loudly here.
        var isCnameToTxt = string.Equals(existingType, "CNAME", StringComparison.OrdinalIgnoreCase) && string.Equals(change.RecordType, "TXT", StringComparison.OrdinalIgnoreCase);
        var isTxtToCname = string.Equals(existingType, "TXT", StringComparison.OrdinalIgnoreCase) && string.Equals(change.RecordType, "CNAME", StringComparison.OrdinalIgnoreCase);
        if (!isCnameToTxt && !isTxtToCname)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Don't know how to replace a {existingType} record with a {change.RecordType} record. Nothing was changed.");
        }

        try
        {
            if (isCnameToTxt)
            {
                var existingRecord = await zone.GetDnsCnameRecords().GetAsync(relativeName, cancellationToken).ConfigureAwait(false);
                await existingRecord.Value.DeleteAsync(WaitUntil.Completed, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var existingRecord = await zone.GetDnsTxtRecords().GetAsync(relativeName, cancellationToken).ConfigureAwait(false);
                await existingRecord.Value.DeleteAsync(WaitUntil.Completed, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // Deliberately ProviderError, not ZoneNotFound - the zone WAS found; this specific
            // record just isn't there anymore (most likely removed since this page loaded, a
            // benign race a retry would clear). Reusing ZoneNotFound's "check the account you
            // authorized" message here would send the admin chasing a permissions problem that
            // doesn't exist.
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"The {existingType} record at {change.Name} no longer exists at Azure DNS - it may have been removed since this page loaded. Nothing was changed; try again.");
        }
        catch (RequestFailedException ex)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Azure rejected deleting the existing {existingType} record: {ex.Message} - nothing was changed.");
        }
        catch (TaskCanceledException)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Looking up or deleting the existing {existingType} record at {change.Name} timed out - nothing was changed; try again.");
        }

        // The delete above succeeded - from here on, any failure means the name now has NO
        // record at all, which is why the remaining failure path returns ReplaceFailedAfterDelete
        // instead of the generic ProviderError. Catching TaskCanceledException alongside
        // RequestFailedException matters specifically here: a transport-level timeout on this call
        // is an Azure.Core TaskCanceledException, not a RequestFailedException, and letting it
        // escape unhandled would hit the generic exception handler with no postMessage ever firing
        // - the same silent-failure gap this outcome exists to prevent.
        try
        {
            if (isCnameToTxt)
            {
                var txtRecords = zone.GetDnsTxtRecords();
                var data = new DnsTxtRecordData { TtlInSeconds = 3600 };
                data.DnsTxtRecords.Add(ToTxtRecordInfo(change.DesiredValue));
                await txtRecords.CreateOrUpdateAsync(WaitUntil.Completed, relativeName, data, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var data = new DnsCnameRecordData { TtlInSeconds = 3600, Cname = change.DesiredValue };
                await zone.GetDnsCnameRecords().CreateOrUpdateAsync(WaitUntil.Completed, relativeName, data, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is RequestFailedException or TaskCanceledException)
        {
            return new DnsPushResult(DnsPushOutcome.ReplaceFailedAfterDelete, $"The old {existingType} record at {change.Name} was deleted, but creating the new {change.RecordType} record failed: {ex.Message} - this name now has no record and needs manual attention.");
        }

        return new DnsPushResult(DnsPushOutcome.Pushed, null);
    }

    /// <summary>The record name relative to its zone, as Azure DNS wants it: "@" for the zone apex itself.</summary>
    internal static string RelativeName(string recordName, string zoneName)
    {
        var name = recordName.TrimEnd('.');
        return string.Equals(name, zoneName.TrimEnd('.'), StringComparison.OrdinalIgnoreCase) ? "@" : name[..^(zoneName.TrimEnd('.').Length + 1)];
    }

    private static DnsTxtRecordInfo ToTxtRecordInfo(string value)
    {
        var info = new DnsTxtRecordInfo();
        foreach (var chunk in TxtValues.Split(value))
        {
            info.Values.Add(chunk);
        }

        return info;
    }

    /// <summary>Replaces only the given values in the TXT record set at relativeName. It edits the set Azure returned, so
    /// the values it isn't changing, the TTL and the set's metadata are written back exactly as they were.</summary>
    private static async Task<DnsPushResult> ReplaceTxtValuesAsync(DnsZoneResource zone, string relativeName, DnsRecordChange change, CancellationToken cancellationToken)
    {
        try
        {
            var txtRecords = zone.GetDnsTxtRecords();
            var data = new DnsTxtRecordData { TtlInSeconds = 3600 };
            var existed = (await txtRecords.ExistsAsync(relativeName, cancellationToken).ConfigureAwait(false)).Value;
            if (existed)
            {
                data = (await txtRecords.GetAsync(relativeName, cancellationToken).ConfigureAwait(false)).Value.Data;
            }

            var plan = TxtValues.PlanReplace(data.DnsTxtRecords.ToList(), record => string.Concat(record.Values), change.ValuesToRemove ?? [], change.DesiredValue);
            if (plan.Problem is not null)
            {
                return new DnsPushResult(DnsPushOutcome.ProviderError, $"{change.Name}: {plan.Problem}");
            }

            foreach (var removed in plan.Removed)
            {
                data.DnsTxtRecords.Remove(removed);
            }

            if (plan.AddNew)
            {
                data.DnsTxtRecords.Add(ToTxtRecordInfo(change.DesiredValue));
            }

            // Only write over the version just read (or, for a new set, only if there still isn't one): a value someone
            // else adds in the meantime then fails this push with a 412 instead of being silently lost.
            await txtRecords.CreateOrUpdateAsync(WaitUntil.Completed, relativeName, data,
                ifMatch: existed ? data.ETag : null, ifNoneMatch: existed ? null : "*", cancellationToken: cancellationToken).ConfigureAwait(false);
            return new DnsPushResult(DnsPushOutcome.Pushed, null);
        }
        catch (RequestFailedException exception) when (exception.Status == 412)
        {
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"The TXT records at {change.Name} changed while this push was running, so nothing was changed. Try again.");
        }
        catch (Exception exception) when (exception is RequestFailedException or TaskCanceledException)
        {
            // A single write to the whole set: if it failed, nothing changed.
            return new DnsPushResult(DnsPushOutcome.ProviderError, $"Azure rejected the record push: {exception.Message}");
        }
    }

    private static async Task<DnsPushResult> ReplaceMxRecordsAsync(DnsZoneResource zone, string relativeName, DnsRecordChange change, CancellationToken cancellationToken)
    {
        if (change.DesiredValues is null || MxRecord.Validate(change.DesiredValues) is not null)
            return new(DnsPushOutcome.ProviderError, "Invalid MX replacement. Nothing was changed.");
        try
        {
            var records = zone.GetDnsMXRecords();
            DnsMXRecordData data;
            var existed = true;
            try { data = (await records.GetAsync(relativeName, cancellationToken).ConfigureAwait(false)).Value.Data; }
            catch (RequestFailedException exception) when (exception.Status == 404)
            {
                existed = false;
                data = new() { TtlInSeconds = 3600 };
            }
            var live = data.DnsMXRecords.Select(record => $"{record.Preference} {record.Exchange}");
            if (MxRecord.Fingerprint(live) != MxRecord.Fingerprint(change.ValuesToRemove ?? []))
                return new(DnsPushOutcome.ProviderError, "MX records changed at Azure DNS. Nothing was changed; reopen the editor.");
            data.DnsMXRecords.Clear();
            foreach (var record in change.DesiredValues.Select(MxRecord.Parse))
                data.DnsMXRecords.Add(new DnsMXRecordInfo { Preference = record.Preference, Exchange = record.Exchange });
            await records.CreateOrUpdateAsync(WaitUntil.Completed, relativeName, data,
                ifMatch: existed ? data.ETag : null, ifNoneMatch: existed ? null : "*", cancellationToken: cancellationToken).ConfigureAwait(false);
            return new(DnsPushOutcome.Pushed, null);
        }
        catch (RequestFailedException exception) when (exception.Status == 412)
        {
            return new(DnsPushOutcome.ProviderError, "MX records changed during the Azure DNS push. Nothing was changed; reopen the editor.");
        }
        catch (Exception exception) when (exception is RequestFailedException or OperationCanceledException or FormatException)
        {
            return new(DnsPushOutcome.ProviderError, $"Azure MX push failed: {exception.Message}. Check current DNS before retrying.");
        }
    }

    /// <summary>Wraps an access token already obtained via the delegated authorization-code
    /// exchange above - ArmClient needs a TokenCredential, but there is nothing for it to actually
    /// fetch here; it already has the one token this whole operation is scoped to.</summary>
    private sealed class FixedTokenCredential : TokenCredential
    {
        private readonly string _accessToken;
        private readonly DateTimeOffset _expiresOn;

        public FixedTokenCredential(string accessToken, DateTimeOffset expiresOn)
        {
            _accessToken = accessToken;
            _expiresOn = expiresOn;
        }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(_accessToken, _expiresOn);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(new AccessToken(_accessToken, _expiresOn));
    }
}
