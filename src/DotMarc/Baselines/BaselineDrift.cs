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
            result.Add(DmarcPolicy(domain, target, now));

        var overrides = DmarcRecordOverrides.Resolve(domain);
        foreach (var conflict in overrides.Conflicts)
            result.Add(new($"DMARC {conflict}", "Group record overrides agree", "Conflicting group values",
                BaselineDriftState.Conflict, domain.DmarcCheckedUtc, null, "Conflicting group overrides"));
        if (overrides.Values.Count > 0)
        {
            var analysis = DmarcRecordAnalysis.Analyse(domain.DmarcRecords);
            foreach (var (name, expectedValue) in overrides.Values)
            {
                var observed = "Not assessed";
                var state = BaselineDriftState.Unknown;
                if (domain.DmarcCheckStatus == DmarcCheckStatus.MissingOwnRecord)
                {
                    observed = "No DMARC record";
                    state = BaselineDriftState.Missing;
                }
                else if (domain.DmarcCheckStatus != DmarcCheckStatus.NotChecked && analysis.Records.Count > 0)
                {
                    if (!analysis.IsValid)
                    {
                        observed = "Invalid DMARC record";
                        state = BaselineDriftState.Invalid;
                    }
                    else
                    {
                        var tag = DmarcTagList.Parse(analysis.Records[0]).FirstOrDefault(tag => tag.IsNamed(name));
                        observed = tag is null ? "Absent" : tag.Raw;
                        var matches = expectedValue is null ? tag is null : tag is not null && MatchesOverride(name, expectedValue, tag.Value);
                        state = matches ? BaselineDriftState.Meets : BaselineDriftState.Differs;
                    }
                }
                result.Add(Check($"DMARC {name}", expectedValue is null ? "Absent" : $"{name}={expectedValue}", observed,
                    state, domain.DmarcCheckedUtc, null, "Record override", domain.DmarcCheckFailedUtc, now));
            }
        }

        var mailChecks = MailChecks(domain, expectations, now);
        result.AddRange(mailChecks.Where(check => check.Item != "DKIM selectors"));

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
        result.AddRange(mailChecks.Where(check => check.Item == "DKIM selectors"));
        return result;
    }

    public static IReadOnlyList<BaselineDriftCheck> MailChecks(Domain domain, DateTimeOffset now) =>
        MailChecks(domain, DomainBaselineResolver.Resolve(domain), now);

    private static IReadOnlyList<BaselineDriftCheck> MailChecks(Domain domain, BaselineExpectations expectations, DateTimeOffset now)
    {
        var result = new List<BaselineDriftCheck>();
        if (expectations.SendingProhibited.Conflict)
            result.Add(new("SPF", "No-sending expectation conflicts", "Not assessed", BaselineDriftState.Conflict, domain.SpfCheckedUtc, null, "Conflicting group baselines"));
        else if (expectations.SendingProhibited.Value == true)
            result.Add(Check("SPF", "Deny all senders at this name", SpfStatusPresentation.GetLabel(domain.SpfCheckStatus),
                NullSpf(domain.SpfCheckStatus), domain.SpfCheckedUtc, domain.SpfCheckDetail, expectations.SendingProhibited.Source, domain.SpfCheckFailedUtc, now));

        if (expectations.ReceivingProhibited.Conflict)
            result.Add(new("MX", "No-receiving expectation conflicts", "Not assessed", BaselineDriftState.Conflict, domain.MxCheckedUtc, null, "Conflicting group baselines"));
        else if (expectations.ReceivingProhibited.Value == true)
            result.Add(Check("MX", "Sole null MX", MxStatusPresentation.GetLabel(domain.MxCheckStatus),
                NullMx(domain.MxCheckStatus), domain.MxCheckedUtc, domain.MxCheckDetail, expectations.ReceivingProhibited.Source, domain.MxCheckFailedUtc, now));

        if (DkimSelectorResolver.Resolve(domain).Count > 0 && !expectations.SendingProhibited.Conflict)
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
            result.Add(Check("DKIM selectors", noSending ? "No usable keys at configured selectors" : "Configured selectors have valid keys",
                DkimStatusPresentation.GetLabel(domain.DkimCheckStatus), state, domain.DkimCheckedUtc,
                domain.DkimCheckDetail, "Configured selectors", domain.DkimCheckFailedUtc, now));
        }
        return result;
    }

    public static BaselineDriftCheck DmarcPolicy(Domain domain, EffectiveDmarcTarget target, DateTimeOffset now)
    {
        var observedPolicy = DmarcPolicyTags.Of(domain);
        var observed = observedPolicy is null ? "No readable policy" : DmarcTargetText.Observed(observedPolicy)
            + (observedPolicy.NonExistentSubdomainPolicy is { } np ? $"; np={np.ToString().ToLowerInvariant()}" : "")
            + (observedPolicy.Testing ? "; t=y" : "");
        return Check("DMARC policy", DmarcTargetText.Policy(target), observed, DmarcState(domain, target), domain.DmarcCheckedUtc,
            string.Join("; ", DmarcTargetCheck.Reasons(domain, target)), target.Source switch
            {
                DmarcTargetSource.Domain => "Domain override",
                DmarcTargetSource.DomainBaseline => "Domain baseline",
                DmarcTargetSource.Group => "Group targets",
                _ => "System default"
            }, domain.DmarcCheckFailedUtc, now);
    }

    private static bool MatchesOverride(string name, string expected, string actual) =>
        name is "rua" or "ruf"
            ? expected.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(actual.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            : string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);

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
