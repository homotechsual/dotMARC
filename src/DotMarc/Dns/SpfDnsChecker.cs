using DotMarc.Data;

namespace DotMarc.Dns;

/// <summary>Checks SPF (RFC 7208) record health at the monitored domain's apex: presence, that
/// exactly one v=spf1 TXT record exists, include/redirect targets and the DNS lookup budget.</summary>
public sealed class SpfDnsChecker : ISpfDnsChecker
{
    private readonly TxtRecordLookup _lookup;
    private readonly SpfLookupCounter _lookupCounter;
    private readonly SpfRangeExpander _rangeExpander;

    public SpfDnsChecker(HttpClient http) : this(http, new TxtRecordLookup(http))
    {
    }

    // Internal, not public: the app registers ITxtRecordLookup too, so a second public constructor would leave
    // typed-client activation with two it could use, and it refuses to choose.
    internal SpfDnsChecker(HttpClient http, ITxtRecordLookup includeLookup)
    {
        _lookup = new TxtRecordLookup(http);
        _lookupCounter = new SpfLookupCounter(includeLookup);
        _rangeExpander = new SpfRangeExpander(includeLookup);
    }

    public async Task<SpfCheckResult> CheckAsync(string domainName, CancellationToken cancellationToken)
    {
        var allTxtRecords = await _lookup.GetTxtValuesAsync(domainName, cancellationToken).ConfigureAwait(false);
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
            return new SpfCheckResult(SpfCheckStatus.NullSpf, $"{domainName} publishes v=spf1 -all: no SPF senders at this name. Mail using a different Return-Path can still pass DMARC through aligned DKIM.", []);
        }

        var record = SpfRecord.Parse(spfRecords[0]);
        var ranges = await _rangeExpander.ExpandAsync(domainName, record, cancellationToken).ConfigureAwait(false);

        var count = await _lookupCounter.CountAsync(domainName, record, cancellationToken).ConfigureAwait(false);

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

}
