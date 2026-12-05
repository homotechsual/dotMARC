using DotMarc.Data;

namespace DotMarc.Baselines;

/// <summary>A reusable set of expectations. A null value leaves that expectation unspecified.</summary>
public sealed class DomainBaseline
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public DomainIntentProfile? SystemIntentProfile { get; set; }
    public bool NeedsRecommendationReview { get; set; }
    public bool? SendingProhibited { get; set; }
    public bool? ReceivingProhibited { get; set; }
    public bool? RequireDmarcReporting { get; set; }
    public bool? ExpectRegularReports { get; set; }
    public DmarcPolicyLevel? TargetDmarcPolicy { get; set; }
    public DmarcPolicyLevel? TargetDmarcSubdomainPolicy { get; set; }
    public DmarcTarget? DmarcTarget => TargetDmarcPolicy is { } policy ? new(policy, TargetDmarcSubdomainPolicy) : null;
}
