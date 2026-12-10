using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Notifications;
using Xunit;

namespace DotMarc.Tests.Baselines;

public sealed class DomainBaselinePreviewTests
{
    private static DomainBaselineInput Input(bool? sending = null, bool? receiving = null,
        bool? destination = null, bool? reports = null) =>
        new("preview", sending, receiving, destination, reports, null, null);

    [Fact]
    public void ConflictsArePerFieldAndHaveNoArbitraryEffectiveValue()
    {
        var a = new DomainBaseline { Name = "A", SendingProhibited = true, ReceivingProhibited = false, ExpectRegularReports = false };
        var b = new DomainBaseline { Name = "B", SendingProhibited = false, ReceivingProhibited = false, RequireDmarcReporting = true };
        var result = DomainBaselinePreview.Resolve(Input(), null, [("Second", b), ("First", a)], Input(false, true, false, true));

        Assert.True(result.SendingProhibited.Conflict);
        Assert.Null(result.SendingProhibited.Value);
        Assert.Equal(["First", "Second"], result.SendingProhibited.Groups);
        Assert.False(result.ReceivingProhibited.Conflict);
        Assert.False(result.ReceivingProhibited.Value);
        Assert.True(result.RequireDmarcReporting.Value);
        Assert.False(result.ExpectRegularReports.Value);
    }

    [Fact]
    public void OverridesWinIndividuallyAndUnspecifiedValuesRetainExistingExpectations()
    {
        var direct = new DomainBaseline { Name = "Direct", SendingProhibited = true };
        var group = new DomainBaseline { Name = "Group", SendingProhibited = true, ReceivingProhibited = true };
        var result = DomainBaselinePreview.Resolve(Input(sending: false), direct,
            [("Group", group)], Input(destination: true, reports: false));

        Assert.False(result.SendingProhibited.Value);
        Assert.Equal("Domain override", result.SendingProhibited.Source);
        Assert.True(result.ReceivingProhibited.Value);
        Assert.Equal("Groups", result.ReceivingProhibited.Source);
        Assert.True(result.RequireDmarcReporting.Value);
        Assert.Equal("Existing", result.RequireDmarcReporting.Source);
        Assert.False(result.ExpectRegularReports.Value);
    }

    [Fact]
    public void DefinitionImpactPreviewsEffectiveExpectationsAndTargetWithoutMutatingAssignments()
    {
        var old = new DomainBaseline { Id = 3, Name = "Special", SendingProhibited = false, TargetDmarcPolicy = DmarcPolicyLevel.None };
        var replacement = new DomainBaseline { Id = 3, Name = "Special", SendingProhibited = true, TargetDmarcPolicy = DmarcPolicyLevel.Reject };
        var domain = new Domain { Name = "example.test", Groups = [new Group { Name = "Client", DomainBaselineId = 3, DomainBaseline = old }] };
        var impact = DomainBaselineChangePreview.ForDefinition(domain, replacement, new DnsRecordSettings());
        Assert.False(impact.Before.SendingProhibited.Value);
        Assert.True(impact.After.SendingProhibited.Value);
        Assert.Equal(DmarcPolicyLevel.None, impact.TargetBefore!.Policy);
        Assert.Equal(DmarcPolicyLevel.Reject, impact.TargetAfter!.Policy);
        Assert.Same(old, domain.Groups[0].DomainBaseline);
    }
}
