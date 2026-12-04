using DotMarc.Psa.NinjaOne;

namespace DotMarc.Psa;

/// <summary>Optional rule-specific ticket fields. Null fields use the PSA's configured defaults.</summary>
public sealed record PsaTicketOverrides
{
    public HaloTicketOverrides? Halo { get; set; }
    public ConnectWiseTicketOverrides? ConnectWise { get; set; }
    public AutotaskTicketOverrides? Autotask { get; set; }
    public NinjaOneTicketOverrides? NinjaOne { get; set; }
    public SuperOpsTicketOverrides? SuperOps { get; set; }

    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        void Positive(int? value, string field)
        {
            if (value is <= 0) problems.Add($"{field} must be a positive ID.");
        }

        Positive(Halo?.TicketTypeId, "HaloPSA ticket type");
        Positive(Halo?.PriorityId, "HaloPSA priority");
        Positive(Halo?.AgentId, "HaloPSA agent");
        Positive(ConnectWise?.StatusId, "ConnectWise status");
        Positive(ConnectWise?.TypeId, "ConnectWise type");
        Positive(ConnectWise?.PriorityId, "ConnectWise priority");
        Positive(Autotask?.QueueId, "Autotask queue");
        Positive(Autotask?.TicketTypeId, "Autotask ticket type");
        Positive(Autotask?.IssueTypeId, "Autotask issue type");
        Positive(Autotask?.PriorityId, "Autotask priority");
        Positive(NinjaOne?.TicketFormId, "NinjaOne ticket form");
        Positive(NinjaOne?.NewStatusId, "NinjaOne status");
        if (NinjaOne?.NewStatusId is NinjaOneOptions.ResolvedStatusId or NinjaOneOptions.ClosedStatusId)
            problems.Add("NinjaOne new ticket status cannot be resolved or closed.");
        if (SuperOps?.NewStatus is { } status && (string.Equals(status, "Resolved", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "Closed", StringComparison.OrdinalIgnoreCase)))
            problems.Add("SuperOps new ticket status cannot be resolved or closed.");
        if (NinjaOne?.TicketType is { } type && !NinjaOneOptions.TicketTypes.Contains(type)) problems.Add("Choose a valid NinjaOne ticket type.");
        if (NinjaOne?.Priority is { } priority && !NinjaOneOptions.Priorities.Contains(priority)) problems.Add("Choose a valid NinjaOne priority.");
        if (NinjaOne?.Severity is { } severity && !NinjaOneOptions.Severities.Contains(severity)) problems.Add("Choose a valid NinjaOne severity.");
        foreach (var (value, label) in new[]
        {
            (SuperOps?.RequestType, "request type"), (SuperOps?.NewStatus, "status"), (SuperOps?.Priority, "priority"),
            (SuperOps?.Urgency, "urgency"), (SuperOps?.Category, "category")
        })
        {
            if (value is not null && (string.IsNullOrWhiteSpace(value) || value.Length > 200 || value != value.Trim()))
                problems.Add($"SuperOps {label} must be a non-empty name of at most 200 characters, without leading or trailing spaces.");
        }

        return problems;
    }
}

public sealed record HaloTicketOverrides
{
    public int? TicketTypeId { get; set; }
    public int? PriorityId { get; set; }
    public int? AgentId { get; set; }
}

public sealed record ConnectWiseTicketOverrides
{
    public int? StatusId { get; set; }
    public int? TypeId { get; set; }
    public int? PriorityId { get; set; }
}

public sealed record AutotaskTicketOverrides
{
    public int? QueueId { get; set; }
    public int? TicketTypeId { get; set; }
    public int? IssueTypeId { get; set; }
    public int? PriorityId { get; set; }
}

public sealed record NinjaOneTicketOverrides
{
    public int? TicketFormId { get; set; }
    public int? NewStatusId { get; set; }
    public string? TicketType { get; set; }
    public string? Priority { get; set; }
    public string? Severity { get; set; }
}

public sealed record SuperOpsTicketOverrides
{
    public string? RequestType { get; set; }
    public string? NewStatus { get; set; }
    public string? Priority { get; set; }
    public string? Urgency { get; set; }
    public string? Category { get; set; }
}
