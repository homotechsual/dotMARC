using DotMarc.Data;
using DotMarc.Notifications;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Reporting;

/// <summary>Open alert events selected by their rule, without changing their lifecycle or notification delivery.</summary>
public static class DashboardRuleAlerts
{
    public static async Task<IReadOnlyList<AlertEvent>> LoadAsync(
        DotMarcDbContext context, IReadOnlyCollection<string> domainNames, bool includeSystem, CancellationToken cancellationToken = default)
    {
        var domainKinds = AlertRuleKinds.All.Where(kind => kind.HasDomainScope).Select(kind => kind.Key).ToArray();
        var systemKinds = AlertRuleKinds.All.Where(kind => !kind.HasDomainScope).Select(kind => kind.Key).ToArray();
        var events = await (
            from alert in context.AlertEvents.AsNoTracking()
            join rule in context.AlertRules.AsNoTracking() on alert.AlertRuleId equals rule.Id
            where !alert.IsResolved && rule.ShowOnDashboard && alert.AlertType == rule.Kind
                && (domainKinds.Contains(alert.AlertType) && domainNames.Contains(alert.DomainName)
                    || includeSystem && systemKinds.Contains(alert.AlertType))
            select alert).ToListAsync(cancellationToken).ConfigureAwait(false);

        return events
            .GroupBy(alert => (alert.AlertRuleId, alert.AlertType, alert.DomainName))
            .Select(group => group.OrderByDescending(alert => alert.CreatedUtc).ThenByDescending(alert => alert.Id).First())
            .OrderByDescending(alert => SeverityRank(alert.Severity))
            .ThenByDescending(alert => alert.CreatedUtc)
            .ThenByDescending(alert => alert.Id)
            .ToList();
    }

    public static IReadOnlyList<AlertEvent> ForDomains(IReadOnlyList<AlertEvent> alerts, IReadOnlySet<string> domainNames) =>
        alerts.Where(alert => AlertRuleKinds.Find(alert.AlertType) is { HasDomainScope: false } || domainNames.Contains(alert.DomainName)).ToList();

    private static int SeverityRank(string severity) => severity switch
    {
        AlertSeverities.Critical => 2,
        AlertSeverities.Warning => 1,
        _ => 0
    };
}
