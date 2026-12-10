using DotMarc.Data;

namespace DotMarc.Notifications;

/// <summary>Limits alerts to domains in the caller's groups; system alerts require unrestricted access.</summary>
public static class AlertAccess
{
    public static IQueryable<AlertEvent> Visible(DotMarcDbContext context, IReadOnlyCollection<int> groupIds)
    {
        var alerts = context.AlertEvents.AsQueryable();
        if (groupIds.Count == 0)
            return alerts;

        var names = context.Domains.Where(domain => domain.Groups.Any(group => groupIds.Contains(group.Id))).Select(domain => domain.Name);
        var domainKinds = AlertRuleKinds.All.Where(kind => kind.HasDomainScope).Select(kind => kind.Key).ToArray();
        return alerts.Where(alert => domainKinds.Contains(alert.AlertType) && names.Contains(alert.DomainName));
    }
}
