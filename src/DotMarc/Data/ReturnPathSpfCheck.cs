namespace DotMarc.Data;

public sealed class ReturnPathSpfCheck
{
    public int Id { get; set; }
    public int DomainId { get; set; }
    public Domain Domain { get; set; } = null!;
    public required string Name { get; set; }
    public SpfCheckStatus Status { get; set; }
    public DateTimeOffset? CheckedUtc { get; set; }
    public string? Detail { get; set; }
    public string? Error { get; set; }
}
