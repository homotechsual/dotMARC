namespace DotMarc.Notifications;

public enum AlertTicketTrigger
{
    Immediate,
    Delay,
    Escalation
}

public enum AlertTicketDeliveryState
{
    Pending,
    Attempting,
    Completed,
    Failed
}

/// <summary>A durable ticket request for one alert. Attempting is retained after an interruption because the PSA
/// may have accepted the request even if dotMARC did not receive its response.</summary>
public sealed class AlertTicketDelivery
{
    public int AlertEventId { get; set; }
    public AlertTicketTrigger Trigger { get; set; }
    public DateTimeOffset? DueUtc { get; set; }
    public AlertTicketDeliveryState State { get; set; } = AlertTicketDeliveryState.Pending;
    public string? Failure { get; set; }
}
