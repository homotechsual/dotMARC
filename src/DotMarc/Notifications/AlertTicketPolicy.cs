using DotMarc.Data;
using DotMarc.Psa;

namespace DotMarc.Notifications;

/// <summary>Rule-specific ticket decisions. Unset decisions inherit the shared group and global defaults.</summary>
public sealed record AlertTicketPolicyOverrides
{
    public bool? Default { get; set; }
    public Dictionary<int, bool> Groups { get; set; } = [];
}

/// <summary>Decides whether an alert creates a ticket in one PSA. Pure, so every case is a plain unit test.
/// Order: the alert rule's ticket mode, its deciding-group override and default, then the shared deciding-group and global
/// rules, then the alert type's registry default.</summary>
public static class AlertTicketPolicy
{
    /// <param name="domain">Must have its links, its <c>Groups</c> and their links loaded (see <see cref="PsaCompanyResolver.IncludeLinks"/>).</param>
    /// <param name="rules">The global rules and the deciding group's rules for this alert type. Rules for other
    /// groups or other alert types are ignored, so passing more than needed is harmless.</param>
    public static bool ShouldCreateTicket(string alertType, Domain domain, PsaKind psa, IReadOnlyCollection<AlertTicketRule> rules, AlertTicketMode mode = AlertTicketMode.FollowRules, AlertTicketPolicyOverrides? overrides = null)
    {
        if (mode != AlertTicketMode.FollowRules)
        {
            return mode == AlertTicketMode.Always;
        }

        var decidingGroup = PsaCompanyResolver.ResolveGroup(domain, psa);
        if (decidingGroup is not null && overrides?.Groups.TryGetValue(decidingGroup.Id, out var groupDecision) == true)
        {
            return groupDecision;
        }
        if (overrides?.Default is { } defaultDecision)
        {
            return defaultDecision;
        }
        if (decidingGroup is not null)
        {
            var groupRule = rules.FirstOrDefault(rule => rule.AlertType == alertType && rule.GroupId == decidingGroup.Id);
            if (groupRule is not null)
            {
                return groupRule.CreateTicket;
            }
        }

        var globalRule = rules.FirstOrDefault(rule => rule.AlertType == alertType && rule.GroupId is null);
        if (globalRule is not null)
        {
            return globalRule.CreateTicket;
        }

        return AlertTypes.Find(alertType)?.CreatesTicketByDefault ?? true;
    }
}
