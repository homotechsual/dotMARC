using System.Text.Json;
using System.Text.Json.Serialization;
using DotMarc.Data;
using DotMarc.DnsPush;

namespace DotMarc.Dns;

/// <summary>Checks SPF (RFC 7208) record health at the monitored domain's apex: presence, that
/// exactly one v=spf1 TXT record exists (RFC 7208 requires exactly one - multiple is a common,
/// real misconfiguration), and the v=spf1 prefix itself. Does not follow include:/redirect= chains
/// or validate the 10-DNS-lookup limit - out of scope, see the design spec's Non-goals.</summary>
public sealed class SpfDnsChecker : ISpfDnsChecker
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly SpfLookupCounter _lookupCounter;
    private readonly SpfRangeExpander _rangeExpander;

    public SpfDnsChecker(HttpClient http) : this(http, new TxtRecordLookup(http))
    {
    }

    // Internal, not public: the app registers ITxtRecordLookup too, so a second public constructor would leave
    // typed-client activation with two it could use, and it refuses to choose.
    internal SpfDnsChecker(HttpClient http, ITxtRecordLookup includeLookup)
    {
        _http = http;
        _lookupCounter = new SpfLookupCounter(includeLookup);
        _rangeExpander = new SpfRangeExpander(includeLookup);
    }

    public async Task<SpfCheckResult> CheckAsync(string domainName, CancellationToken cancellationToken)
    {
        var allTxtRecords = await QueryAllTxtAsync(domainName, cancellationToken).ConfigureAwait(false);
        var spfRecords = allTxtRecords.Where(r => r.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase)).ToList();

        if (spfRecords.Count == 0)
        {
            // A record that mentions "spf" but doesn't start with the required "v=spf1" prefix
            // (a wrong/typo'd version tag such as "v=spf2", or a missing "v=") is a real,
            // distinguishable misconfiguration - worth telling apart from "no SPF record was
            // even attempted."
            var nearMiss = allTxtRecords.FirstOrDefault(r => r.Contains("spf", StringComparison.OrdinalIgnoreCase));
            if (nearMiss is not null)
            {
                return new SpfCheckResult(SpfCheckStatus.Misconfigured, $"{domainName} has a record that looks like SPF but doesn't start with v=spf1: {nearMiss}");
            }
            return new SpfCheckResult(SpfCheckStatus.MissingRecord, $"No SPF (v=spf1) TXT record found at {domainName}", []);
        }
        if (spfRecords.Count > 1)
        {
            return new SpfCheckResult(SpfCheckStatus.MultipleRecords, $"{domainName} has {spfRecords.Count} SPF records - RFC 7208 requires exactly one");
        }

        // The spfRecords[0]["v=spf1".Length..] slice is safe because spfRecords was already
        // filtered to records StartsWith("v=spf1", ...) above.
        var mechanisms = spfRecords[0]["v=spf1".Length..]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (mechanisms.Length == 1 && string.Equals(mechanisms[0], "-all", StringComparison.OrdinalIgnoreCase))
        {
            return new SpfCheckResult(SpfCheckStatus.NullSpf, $"{domainName} publishes a null SPF record (v=spf1 -all) - no senders are authorized to send mail as this domain.", []);
        }

        var record = SpfRecord.Parse(spfRecords[0]);
        var ranges = await _rangeExpander.ExpandAsync(domainName, record, cancellationToken).ConfigureAwait(false);

        SpfLookupCount count;
        try
        {
            count = await _lookupCounter.CountAsync(domainName, record, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            // A lookup that fails is a resolver problem, not the domain's: leave the check as it would have been.
            return new SpfCheckResult(SpfCheckStatus.Ok, null, ranges);
        }

        if (count.IsOverLimit)
        {
            var costliest = count.TermCosts.OrderByDescending(cost => cost.Lookups).Take(3).Select(cost => $"{cost.Term} ({cost.Lookups})");
            return new SpfCheckResult(SpfCheckStatus.TooManyLookups,
                $"{domainName}'s SPF record needs {count.Total}{(count.Total > 20 ? " or more" : "")} DNS lookups. Receivers stop at {SpfLookupCount.Limit}, so SPF fails. Costliest: {string.Join(", ", costliest)}.", ranges);
        }

        if (count.MissingTargets.Count > 0)
        {
            return new SpfCheckResult(SpfCheckStatus.Misconfigured,
                $"{domainName}'s SPF record points at {string.Join(", ", count.MissingTargets)}, which {(count.MissingTargets.Count == 1 ? "has" : "have")} no SPF record.", ranges);
        }

        return new SpfCheckResult(SpfCheckStatus.Ok, null, ranges);
    }

    /// <summary>Unlike DmarcDnsChecker/TlsrptDnsChecker's QueryTxtAsync (which only returns the
    /// first TXT answer), this returns every TXT record at the name - detecting "multiple SPF
    /// records" requires seeing all of them, not just the first.</summary>
    private async Task<List<string>> QueryAllTxtAsync(string name, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"dns-query?name={Uri.EscapeDataString(name)}&type=TXT");
        request.Headers.Accept.ParseAdd("application/dns-json");
        var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<DnsOverHttpsResponse>(body, JsonOptions)!;
        return (parsed.Answer ?? [])
            .Where(a => a.Type == 16)
            .Select(a => DnsRecordLookupParsing.DecodeTxtValue(a.Data))
            .ToList();
    }

    private sealed record DnsOverHttpsResponse([property: JsonPropertyName("Answer")] List<DnsAnswer>? Answer);
    private sealed record DnsAnswer([property: JsonPropertyName("type")] int Type, [property: JsonPropertyName("data")] string Data);
}
