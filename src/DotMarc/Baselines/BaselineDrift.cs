using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.Notifications;
using DotMarc.Reporting;

namespace DotMarc.Baselines;

public enum BaselineDriftState
{
    Meets,
    Differs,
    Missing,
    Invalid,
    Unknown,
    Stale,
    LookupFailed,
    Conflict
}

public sealed record BaselineDriftCheck(
    string Item, string Expected, string Observed, BaselineDriftState State,
    DateTimeOffset? CheckedUtc, string? Detail, string Source, DateTimeOffset? FailedUtc = null);

/// <summary>Compares declared DNS expectations with the last stored observations, without performing DNS lookups.</summary>
public static class BaselineDrift
{
    // Checks become due after 24 hours; allow another day for polling and transient outages.
    public static readonly TimeSpan ObservationLifetime = TimeSpan.FromHours(48);

    public static IReadOnlyList<BaselineDriftCheck> Evaluate(Domain domain, DnsRecordSettings settings, DateTimeOffset now, string? mailboxAddress = null)
    {
        var result = new List<BaselineDriftCheck>();
        var expectations = DomainBaselineResolver.Resolve(domain);
        var target = DmarcTargetResolver.Resolve(domain, settings);
        if (target is not null)
        {
            var observedPolicy = DmarcPolicyTags.Of(domain);
            var observed = observedPolicy is null ? "No readable policy" : DmarcTargetText.Observed(observedPolicy)
                + (observedPolicy.NonExistentSubdomainPolicy is { } np ? $"; np={np.ToString().ToLowerInvariant()}" : "")
                + (observedPolicy.Testing ? "; t=y" : "");
            var state = DmarcState(domain, target);
            result.Add(Check("DMARC policy", DmarcTargetText.Policy(target), observed, state, domain.DmarcCheckedUtc,
                string.Join("; ", DmarcTargetCheck.Reasons(domain, target)), target.Source switch
                {
                    DmarcTargetSource.Domain => "Domain override",
                    DmarcTargetSource.DomainBaseline => "Domain baseline",
                    DmarcTargetSource.Group => "Group targets",
                    _ => "System default"
                }, domain.DmarcCheckFailedUtc, now));
        }

        if (expectations.SendingProhibited.Conflict)
            result.Add(new("SPF", "No-sending expectation conflicts", "Not assessed", BaselineDriftState.Conflict, domain.SpfCheckedUtc, null, "Conflicting group baselines"));
        else if (expectations.SendingProhibited.Value == true)
        {
            var state = NullSpf(domain.SpfCheckStatus);
            result.Add(Check("SPF", "Deny all senders at this name", SpfStatusPresentation.GetLabel(domain.SpfCheckStatus),
                state, domain.SpfCheckedUtc, domain.SpfCheckDetail, expectations.SendingProhibited.Source, domain.SpfCheckFailedUtc, now));
        }

        if (expectations.ReceivingProhibited.Conflict)
            result.Add(new("MX", "No-receiving expectation conflicts", "Not assessed", BaselineDriftState.Conflict, domain.MxCheckedUtc, null, "Conflicting group baselines"));
        else if (expectations.ReceivingProhibited.Value == true)
        {
            var state = NullMx(domain.MxCheckStatus);
            result.Add(Check("MX", "Sole null MX", MxStatusPresentation.GetLabel(domain.MxCheckStatus),
                state, domain.MxCheckedUtc, domain.MxCheckDetail, expectations.ReceivingProhibited.Source, domain.MxCheckFailedUtc, now));
        }

        if (expectations.RequireDmarcReporting.Conflict)
            result.Add(new("DMARC reporting", "Reporting expectation conflicts", "Not assessed", BaselineDriftState.Conflict,
                domain.DmarcCheckedUtc, null, "Conflicting group baselines"));
        else if (expectations.RequireDmarcReporting.Value == true)
        {
            var state = BaselineDriftState.Unknown;
            var observed = "Not assessed";
            if (domain.DmarcCheckStatus == DmarcCheckStatus.NotChecked)
            {
                state = BaselineDriftState.Unknown;
            }
            else if (domain.DmarcCheckStatus == DmarcCheckStatus.MissingOwnRecord)
            {
                state = BaselineDriftState.Missing;
                observed = "No DMARC record";
            }
            else if (domain.DmarcProblems.Select(DmarcRecordProblem.Parse).OfType<DmarcRecordProblem>().Any(problem => problem.Kind.IsBreaking()))
            {
                state = BaselineDriftState.Invalid;
                observed = "Invalid DMARC record";
            }
            else if (!string.IsNullOrWhiteSpace(mailboxAddress) && domain.DmarcRecords.Count > 0)
            {
                var analysis = DmarcRecordAnalysis.Analyse(domain.DmarcRecords);
                if (analysis.Problems.Any(problem => problem.Kind.IsBreaking()))
                {
                    observed = "Invalid DMARC record";
                    state = BaselineDriftState.Invalid;
                }
                else if (analysis.Records.Count == 1)
                {
                    var destinations = DotMarc.Dns.DmarcRua.Parse(analysis.Records[0]);
                    observed = destinations.Count == 0 ? "No report destination" : string.Join(", ", destinations.Select(destination => destination.HasMailtoScheme ? destination.Address : $"{destination.Address} (missing mailto:)"));
                    state = destinations.Any(destination => !destination.HasMailtoScheme)
                        ? BaselineDriftState.Invalid
                        : destinations.Select(destination => destination.Address).Distinct(StringComparer.OrdinalIgnoreCase).Count() > DmarcDnsChecker.MaxReportAddresses
                          || !destinations.Any(destination => string.Equals(destination.Address, mailboxAddress, StringComparison.OrdinalIgnoreCase))
                            ? BaselineDriftState.Differs : BaselineDriftState.Meets;
                }
            }
            result.Add(Check("DMARC reporting", "Send reports to dotMARC", observed, state, domain.DmarcCheckedUtc,
                state == BaselineDriftState.Unknown && string.IsNullOrWhiteSpace(mailboxAddress) ? "The dotMARC reporting mailbox is not configured." : null,
                expectations.RequireDmarcReporting.Source, domain.DmarcCheckFailedUtc, now));
        }
        return result;
    }

    public static BaselineDriftState NullSpf(SpfCheckStatus status) => status switch
    {
        SpfCheckStatus.NotChecked => BaselineDriftState.Unknown,
        SpfCheckStatus.NullSpf => BaselineDriftState.Meets,
        SpfCheckStatus.Ok => BaselineDriftState.Differs,
        SpfCheckStatus.MissingRecord => BaselineDriftState.Missing,
        _ => BaselineDriftState.Invalid
    };

    public static BaselineDriftState NullMx(MxCheckStatus status) => status switch
    {
        MxCheckStatus.NotChecked => BaselineDriftState.Unknown,
        MxCheckStatus.NullMx => BaselineDriftState.Meets,
        MxCheckStatus.Ok => BaselineDriftState.Differs,
        MxCheckStatus.MissingRecord => BaselineDriftState.Missing,
        _ => BaselineDriftState.Invalid
    };

    private static BaselineDriftState DmarcState(Domain domain, EffectiveDmarcTarget target)
    {
        if (DmarcTargetCheck.Outcome(domain, target) == DmarcTargetOutcome.NeedsChecking)
            return BaselineDriftState.Unknown;
        if (domain.DmarcCheckStatus == DmarcCheckStatus.MissingOwnRecord)
            return BaselineDriftState.Missing;
        if (domain.DmarcProblems.Select(DmarcRecordProblem.Parse).OfType<DmarcRecordProblem>()
            .Any(problem => problem.Kind.IsBreaking()) || domain.DmarcPolicy is null)
            return BaselineDriftState.Invalid;
        return DmarcTargetCheck.Outcome(domain, target) == DmarcTargetOutcome.Meets
            ? BaselineDriftState.Meets : BaselineDriftState.Differs;
    }

    internal static BaselineDriftCheck Check(string item, string expected, string observed, BaselineDriftState state,
        DateTimeOffset? checkedUtc, string? detail, string source, DateTimeOffset? failedUtc, DateTimeOffset now)
    {
        if (failedUtc is not null && (checkedUtc is null || failedUtc > checkedUtc))
            state = BaselineDriftState.LookupFailed;
        else if (checkedUtc is null)
            state = BaselineDriftState.Unknown;
        else if (state != BaselineDriftState.Unknown && checkedUtc < now - ObservationLifetime)
            state = BaselineDriftState.Stale;
        return new(item, expected, observed, state, checkedUtc, string.IsNullOrWhiteSpace(detail) ? null : detail, source, failedUtc);
    }
}
