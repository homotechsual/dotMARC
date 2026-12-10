namespace DotMarc.Notifications;

/// <summary>A default alert rule's shared ticket decision. A null rule ID retains a legacy decision until its default rule
/// exists, including for retired alert types. A null group is the shared default; otherwise it is a group override.</summary>
public sealed class AlertTicketRule
{
    public int Id { get; set; }
    public required string AlertType { get; set; }
    public int? AlertRuleId { get; set; }
    public int? GroupId { get; set; }
    public bool CreateTicket { get; set; }
}
