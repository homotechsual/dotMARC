using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Reporting;

namespace DotMarc.Baselines;

public enum DomainHealth
{
    Healthy,
    OneIssue,
    MultipleIssues,
    NeedsChecking
}

public sealed record DomainSecurityAssessment(Domain Domain, IReadOnlyList<BaselineDriftCheck> Checks)
{
    public int Issues => Checks.Count(check => check.State is BaselineDriftState.Differs or BaselineDriftState.Missing or BaselineDriftState.Invalid);
    public bool NeedsChecking => Checks.Count == 0 || Checks.Any(check => check.State is BaselineDriftState.Unknown
        or BaselineDriftState.Stale or BaselineDriftState.LookupFailed or BaselineDriftState.Conflict);
    public DomainHealth Health => Issues switch
    {
        >= 2 => DomainHealth.MultipleIssues,
        1 => DomainHealth.OneIssue,
        _ when NeedsChecking => DomainHealth.NeedsChecking,
        _ => DomainHealth.Healthy
    };
}

/// <summary>Configuration compliance for the monitored domains already authorised and filtered by the caller.</summary>
public sealed record BaselineSecurityScore(IReadOnlyList<DomainSecurityAssessment> Domains)
{
    public int Total => Domains.Count;
    public int Passing => Domains.Count(domain => domain.Health == DomainHealth.Healthy);
    public double? Percentage => Total == 0 ? null : (double)Passing / Total;

    public static BaselineSecurityScore Build(IEnumerable<Domain> domains, DnsRecordSettings settings, DateTimeOffset now, string? mailboxAddress)
    {
        var assessments = domains.Where(domain => domain.IsMonitored).DistinctBy(domain => domain.Id)
            .Select(domain => Assess(domain, settings, now, mailboxAddress))
            .OrderBy(assessment => assessment.Domain.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new(assessments);
    }

    private static DomainSecurityAssessment Assess(Domain domain, DnsRecordSettings settings, DateTimeOffset now, string? mailboxAddress)
    {
        var checks = BaselineDrift.Evaluate(domain, settings, now, mailboxAddress).ToList();
        var expectations = DomainBaselineResolver.Resolve(domain);
        var reporting = checks.SingleOrDefault(check => check.Item == "DMARC reporting");
        if (reporting?.State == BaselineDriftState.Meets)
        {
            // Authorization is aggregated for the mailboxes in the stored record. An older result
            // cannot establish authorization for a subsequently observed set of destinations.
            var destinations = domain.DmarcRecords.SelectMany(DotMarc.Dns.DmarcRua.Parse)
                .Where(entry => entry.HasMailtoScheme && entry.Address.Contains('@'))
                .Select(entry => entry.Address).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var ambiguousFailure = domain.DmarcAuthorizationCheckStatus == DmarcAuthorizationCheckStatus.Missing && destinations > 1;
            var state = domain.DmarcAuthorizationCheckedUtc < domain.DmarcCheckedUtc
                ? BaselineDriftState.Unknown
                : domain.DmarcAuthorizationCheckStatus switch
                {
                    DmarcAuthorizationCheckStatus.Ok or DmarcAuthorizationCheckStatus.NotApplicable => BaselineDriftState.Meets,
                    DmarcAuthorizationCheckStatus.Missing when ambiguousFailure => BaselineDriftState.Unknown,
                    DmarcAuthorizationCheckStatus.Missing => BaselineDriftState.Missing,
                    _ => BaselineDriftState.Unknown
                };
            checks.Add(BaselineDrift.Check("DMARC reporting authorization", "Configured report destinations authorized",
                domain.DmarcAuthorizationCheckStatus.ToString(), state, domain.DmarcAuthorizationCheckedUtc,
                ambiguousFailure ? "The aggregate authorization result does not identify whether the required mailbox is affected." : domain.DmarcAuthorizationCheckDetail,
                "Reporting requirement", domain.DmarcAuthorizationCheckFailedUtc, now));
        }

        if (domain.DkimSelectors.Count > 0 && !expectations.SendingProhibited.Conflict)
        {
            var noSending = expectations.SendingProhibited.Value == true;
            var state = (noSending, domain.DkimCheckStatus) switch
            {
                (true, DkimCheckStatus.NoSendingKeys) or (false, DkimCheckStatus.Ok) => BaselineDriftState.Meets,
                (true, DkimCheckStatus.UnexpectedSendingKey) => BaselineDriftState.Differs,
                (false, DkimCheckStatus.Missing) => BaselineDriftState.Missing,
                (_, DkimCheckStatus.Misconfigured) => BaselineDriftState.Invalid,
                _ => BaselineDriftState.Unknown
            };
            checks.Add(BaselineDrift.Check("DKIM selectors", noSending ? "No usable keys at configured selectors" : "Configured selectors have valid keys",
                DkimStatusPresentation.GetLabel(domain.DkimCheckStatus), state, domain.DkimCheckedUtc,
                domain.DkimCheckDetail, "Configured selectors", domain.DkimCheckFailedUtc, now));
        }

        if (domain.MtaStsEnabled && !expectations.ReceivingProhibited.Conflict && expectations.ReceivingProhibited.Value != true)
        {
            var state = domain.MtaStsStatus switch
            {
                MtaStsStatus.Active => BaselineDriftState.Meets,
                MtaStsStatus.Failed => BaselineDriftState.Invalid,
                _ => BaselineDriftState.Unknown
            };
            checks.Add(BaselineDrift.Check("MTA-STS hosting", "Active", MtaStsStatusPresentation.GetLabel(domain.MtaStsStatus),
                state, domain.MtaStsCheckedUtc, domain.MtaStsCheckDetail, "Enabled MTA-STS", domain.MtaStsCheckFailedUtc, now));
            state = domain.TlsrptCheckStatus switch
            {
                TlsrptCheckStatus.Ok => BaselineDriftState.Meets,
                TlsrptCheckStatus.MissingOwnRecord => BaselineDriftState.Missing,
                TlsrptCheckStatus.Misconfigured => BaselineDriftState.Invalid,
                _ => BaselineDriftState.Unknown
            };
            checks.Add(BaselineDrift.Check("TLS reporting", "Valid TLS reporting record", domain.TlsrptCheckStatus.ToString(),
                state, domain.TlsrptCheckedUtc, domain.TlsrptCheckDetail, "Enabled MTA-STS", domain.TlsrptCheckFailedUtc, now));
        }
        return new(domain, checks);
    }
}
