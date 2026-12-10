using DotMarc.Data;
using DotMarc.Baselines;

namespace DotMarc.Notifications;

public static class MissingReportCheck
{
    public static bool IsOverdue(Domain domain, int days, DateTimeOffset now)
    {
        if (days is < 1 or > 90) throw new ArgumentOutOfRangeException(nameof(days));
        if (!DomainBaselineResolver.OperationalExpectRegularReports(domain)) return false;
        return (domain.LastReportReceivedUtc ?? domain.FirstSeenUtc) < now.AddDays(-days);
    }

    public static bool IsOverdue(Domain domain, AlertRuleSet rules, DateTimeOffset now) =>
        rules.For(AlertTypes.MissedReport, DomainFacts.FromDomain(domain, now))
            .Any(rule => IsOverdue(domain, rule.Int(AlertRuleParameterKeys.MissingDays), now));
}
