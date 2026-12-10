using DotMarc.Data;
using DotMarc.Notifications;

namespace DotMarc.Baselines;

public sealed record DomainBaselineImpact(string DomainName, BaselineExpectations Before, BaselineExpectations After,
    EffectiveDmarcTarget? TargetBefore, EffectiveDmarcTarget? TargetAfter);

public static class DomainBaselineChangePreview
{
    public static DomainBaselineImpact ForDefinition(Domain domain, DomainBaseline replacement, DnsRecordSettings settings)
    {
        var proposed = new Domain
        {
            Name = domain.Name, IsMonitored = domain.IsMonitored, IntentProfile = domain.IntentProfile,
            DomainBaselineId = domain.DomainBaselineId,
            SendingProhibited = domain.SendingProhibited, ReceivingProhibited = domain.ReceivingProhibited,
            RequireDmarcReporting = domain.RequireDmarcReporting,
            SendingProhibitedOverride = domain.SendingProhibitedOverride,
            ReceivingProhibitedOverride = domain.ReceivingProhibitedOverride,
            RequireDmarcReportingOverride = domain.RequireDmarcReportingOverride,
            ExpectRegularReportsOverride = domain.ExpectRegularReportsOverride,
            TargetDmarcPolicy = domain.TargetDmarcPolicy, TargetDmarcSubdomainPolicy = domain.TargetDmarcSubdomainPolicy,
            DomainBaseline = domain.DomainBaselineId == replacement.Id ? replacement : domain.DomainBaseline,
            Groups = domain.Groups.Select(g => new Group
            {
                Name = g.Name, IntentProfile = g.IntentProfile, DomainBaselineId = g.DomainBaselineId, TargetDmarcPolicy = g.TargetDmarcPolicy,
                TargetDmarcSubdomainPolicy = g.TargetDmarcSubdomainPolicy,
                DomainBaseline = g.DomainBaselineId == replacement.Id ? replacement : g.DomainBaseline
            }).ToList()
        };
        return new(domain.Name, DomainBaselineResolver.Resolve(domain), DomainBaselineResolver.Resolve(proposed),
            DmarcTargetResolver.Resolve(domain, settings), DmarcTargetResolver.Resolve(proposed, settings));
    }
}
