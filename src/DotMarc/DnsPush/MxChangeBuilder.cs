using System.Text.Json;
using DotMarc.Dns;

namespace DotMarc.DnsPush;

public sealed record MxPushPayload(List<string> Proposed, string Fingerprint)
{
    public string Serialize() => JsonSerializer.Serialize(this);
}

public sealed class MxChangeBuilder(IObservedDnsRecordLookup lookup) : IDnsChangeBuilder
{
    public string Target => "mx";
    public string RequiredPolicy => "DomainsEdit";
    public bool WritesToDomainZone => true;

    public async Task<DnsChangePlan> BuildAsync(DnsPushRequest request, CancellationToken cancellationToken)
    {
        MxPushPayload? payload;
        try { payload = JsonSerializer.Deserialize<MxPushPayload>(request.Payload ?? "null"); }
        catch (JsonException) { return DnsChangePlan.Refuse("invalid"); }
        if (payload?.Proposed is null || payload.Proposed.Any(value => value is null) || MxRecord.Validate(payload.Proposed) is not null)
            return DnsChangePlan.Refuse("invalid");
        try
        {
            var live = await MxRecord.LookupAsync(lookup, request.Domain.Name, cancellationToken).ConfigureAwait(false);
            if (MxRecord.Fingerprint(live) != payload.Fingerprint) return DnsChangePlan.Refuse("mx-changed");
            if (MxRecord.Fingerprint(payload.Proposed) == payload.Fingerprint) return DnsChangePlan.Refuse("nothing-to-push");
            var proposed = MxRecord.Normalize(payload.Proposed);
            return DnsChangePlan.Of(new DnsRecordChange(DnsRecordChangeKind.ReplaceMxRecords, "MX", request.Domain.Name,
                string.Join(" | ", proposed), live.Count == 0 ? null : string.Join(" | ", live), request.DomainZone!,
                ValuesToRemove: live, DesiredValues: proposed));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && exception is HttpRequestException or OperationCanceledException or JsonException or FormatException)
        {
            return DnsChangePlan.Refuse("error");
        }
    }
}
