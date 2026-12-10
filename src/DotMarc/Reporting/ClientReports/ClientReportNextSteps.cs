using System.Globalization;
using DotMarc.Baselines;
using DotMarc.Data;

namespace DotMarc.Reporting.ClientReports;

/// <summary>The "what to do next" list: fixed rules with fixed wording, never free text, in the order the spec gives.</summary>
public static class ClientReportNextSteps
{
    public const string NothingToDo = "Nothing to do. Every domain is protected.";
    public const string NoDomains = "No domains are being reported on yet.";
    private const double FailingSenderShare = 0.05;

    public static IReadOnlyList<string> For(IReadOnlyList<Domain> domains, IReadOnlyList<ClientReportDomain> reportDomains, CultureInfo? culture = null)
    {
        if (domains.Count == 0)
        {
            return [NoDomains];
        }

        var rows = reportDomains.ToDictionary(row => row.Name, StringComparer.OrdinalIgnoreCase);
        var steps = new List<string>();

        // No policy found is monitoring too, as the portal and the status column treat it, unless there's no record at
        // all, which gets the single step of publishing one below.
        foreach (var domain in domains.Where(domain => domain.DmarcPolicy == DmarcPolicyLevel.None
            || (domain.DmarcPolicy is null && domain.DmarcCheckStatus != DmarcCheckStatus.MissingOwnRecord)))
        {
            steps.Add($"Move {domain.Name} from monitoring to a quarantine policy, so mail that fails DMARC is sent to spam.");
        }

        foreach (var domain in domains.Where(domain => domain.DmarcPolicy == DmarcPolicyLevel.Quarantine && !CheckSteps(domain).Any()))
        {
            steps.Add($"When you're ready, move {domain.Name} to a reject policy.");
        }

        steps.AddRange(domains.SelectMany(CheckSteps));

        foreach (var domain in domains)
        {
            if (!rows.TryGetValue(domain.Name, out var row) || row.Messages == 0)
            {
                continue;
            }

            foreach (var sender in row.TopSenders.Where(sender => (sender.Service ?? sender.Owner) is not null && (double)sender.Failing / row.Messages > FailingSenderShare))
            {
                steps.Add(string.Create(culture ?? CultureInfo.InvariantCulture,
                    $"{sender.Service ?? sender.Owner} sent {sender.Failing:N0} messages as {domain.Name} that failed DMARC. If they send for you, add them to SPF or set up DKIM for them."));
            }
        }

        foreach (var domain in domains.Where(domain => DomainBaselineResolver.OperationalExpectRegularReports(domain) && (!rows.TryGetValue(domain.Name, out var row) || row.Messages == 0)))
        {
            steps.Add($"No DMARC reports arrived for {domain.Name}. Check its DMARC record's reporting address.");
        }

        return steps.Count == 0 ? [NothingToDo] : steps.Distinct(StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<string> CheckSteps(Domain domain)
    {
        var name = domain.Name;
        var reportingStep = $"Add the record that lets {name}'s DMARC reports reach your reporting mailbox.";
        switch (domain.DmarcCheckStatus)
        {
            case DmarcCheckStatus.MissingOwnRecord: yield return $"Publish a DMARC record for {name}."; break;
            case DmarcCheckStatus.Misconfigured: yield return $"Fix the DMARC record for {name}. Receivers may ignore it as it is."; break;
            case DmarcCheckStatus.MissingAuthorizationRecord: yield return reportingStep; break;
            case DmarcCheckStatus.TooManyReportAddresses: yield return $"The DMARC record for {name} lists too many report addresses. Cut it to two or fewer so reports reach your reporting mailbox."; break;
        }

        if (domain.DmarcAuthorizationCheckStatus == DmarcAuthorizationCheckStatus.Missing) yield return reportingStep;

        switch (domain.SpfCheckStatus)
        {
            case SpfCheckStatus.MissingRecord: yield return $"Publish an SPF record for {name}."; break;
            case SpfCheckStatus.MultipleRecords: yield return $"{name} has more than one SPF record. Merge them into one."; break;
            case SpfCheckStatus.Misconfigured: yield return $"Fix the SPF record for {name}. It has errors."; break;
            case SpfCheckStatus.TooManyLookups: yield return $"The SPF record for {name} needs more than 10 DNS lookups. Trim or flatten its includes."; break;
        }
        if (DomainBaselineResolver.OperationalSending(domain) && domain.SpfCheckStatus == SpfCheckStatus.Ok)
            yield return $"Review sending intent for {name}: SPF still authorizes senders. Use null SPF at this name if it must not send.";

        switch (domain.MxCheckStatus)
        {
            case MxCheckStatus.MissingRecord: yield return $"{name} has no MX record. Receivers may fall back to A/AAAA records; publish an MX, or sole null MX (0 .) if it must not receive."; break;
            case MxCheckStatus.UnresolvableTarget: yield return $"The mail server named in {name}'s MX record doesn't resolve. Fix the MX record."; break;
            case MxCheckStatus.Misconfigured: yield return $"Fix the MX record for {name}; null MX must be the sole record with priority 0 and target '.'."; break;
        }
        if (DomainBaselineResolver.OperationalReceiving(domain) && domain.MxCheckStatus == MxCheckStatus.Ok)
            yield return $"Review receiving intent for {name}: MX still accepts mail. Use sole null MX (0 .) if it must not receive.";

        switch (domain.DkimCheckStatus)
        {
            case DkimCheckStatus.Missing when DomainBaselineResolver.OperationalSending(domain): yield return $"Recheck configured DKIM selectors for {name}; no-sending intent expects absent or revoked keys, not replacement sending keys."; break;
            case DkimCheckStatus.Missing: yield return $"A DKIM key for {name} is missing from DNS. Publish it again with the service that sends as {name}."; break;
            case DkimCheckStatus.Misconfigured when DomainBaselineResolver.OperationalSending(domain): yield return $"Check the malformed DKIM records for {name}; remove unused keys or revoke them with an empty p= tag."; break;
            case DkimCheckStatus.Misconfigured: yield return $"A DKIM key for {name} is published incorrectly. Check it with the service that sends as {name}."; break;
            case DkimCheckStatus.UnexpectedSendingKey: yield return $"Review sending intent and unused DKIM keys for {name}, which is explicitly configured not to send. Investigate any service still signing as it."; break;
        }

        switch (domain.TlsrptCheckStatus)
        {
            case TlsrptCheckStatus.MissingOwnRecord: yield return $"Publish a TLS reporting record for {name}, so delivery problems are reported."; break;
            case TlsrptCheckStatus.Misconfigured: yield return $"Fix the TLS reporting record for {name}."; break;
        }

        if (domain.MtaStsStatus == MtaStsStatus.Failed) yield return $"MTA-STS for {name} is failing. Check its policy host.";
    }
}
