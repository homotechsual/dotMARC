using DotMarc.Baselines;
using DotMarc.Api;
using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Portal;
using DotMarc.Reporting.ClientReports;
using Xunit;

namespace DotMarc.Tests.Baselines;

public sealed class DomainIntentProfileTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(DomainIntentProfile.Active, true)]
    [InlineData(DomainIntentProfile.Parked, false)]
    [InlineData(DomainIntentProfile.Alias, false)]
    public void GroupProfileControlsMissingReportsWithoutChangingMonitoring(DomainIntentProfile profile, bool overdue)
    {
        var domain = new Domain
        {
            Name = "example.com", IsMonitored = true, FirstSeenUtc = Now.AddDays(-20),
            Groups = [new Group { Name = "One", IntentProfile = profile }]
        };
        Assert.Equal(overdue, MissingReportCheck.IsOverdue(domain, 3, Now));
        Assert.True(domain.IsMonitored);
    }

    [Fact]
    public void DomainProfileOverridesConflictingGroups()
    {
        var domain = new Domain
        {
            Name = "example.com", IsMonitored = true, IntentProfile = DomainIntentProfile.Alias,
            Groups = [new Group { Name = "A", IntentProfile = DomainIntentProfile.Active },
                      new Group { Name = "B", IntentProfile = DomainIntentProfile.Parked }]
        };
        var result = DomainIntentProfileResolver.Resolve(domain);
        Assert.False(result.Conflict);
        Assert.Equal(DomainIntentProfile.Alias, result.Profile);
        Assert.False(result.ExpectRegularReports);
        Assert.Equal("Domain", result.Source);
    }

    [Fact]
    public void AgreeingGroupsInheritProfileAndIgnoreUnassignedGroups()
    {
        var domain = new Domain
        {
            Name = "example.com", IsMonitored = true,
            Groups = [new Group { Name = "A", IntentProfile = DomainIntentProfile.Parked },
                      new Group { Name = "B" }, new Group { Name = "C", IntentProfile = DomainIntentProfile.Parked }]
        };
        var result = DomainIntentProfileResolver.Resolve(domain);
        Assert.False(result.Conflict);
        Assert.Equal(DomainIntentProfile.Parked, result.Profile);
        Assert.Equal("Group", result.Source);
        Assert.False(result.ExpectRegularReports);
    }

    [Fact]
    public void ConflictsAndUnassignedDomainsRetainTheExistingReportSetting()
    {
        var domain = new Domain
        {
            Name = "example.com", IsMonitored = true,
            Groups = [new Group { Name = "A", IntentProfile = DomainIntentProfile.Active },
                      new Group { Name = "B", IntentProfile = DomainIntentProfile.Parked }]
        };
        var conflict = DomainIntentProfileResolver.Resolve(domain);
        Assert.True(conflict.Conflict);
        Assert.Null(conflict.Profile);
        Assert.True(conflict.ExpectRegularReports);
        domain.Groups.Clear();
        Assert.True(DomainIntentProfileResolver.Resolve(domain).ExpectRegularReports);
        domain.IsMonitored = false;
        Assert.False(DomainIntentProfileResolver.Resolve(domain).ExpectRegularReports);
    }

    [Fact]
    public void ExplicitReportChoiceOverridesProfileButNotMonitoring()
    {
        var domain = new Domain { Name = "example.com", IsMonitored = true, IntentProfile = DomainIntentProfile.Parked, ExpectRegularReportsOverride = true };
        Assert.True(DomainIntentProfileResolver.Resolve(domain).ExpectRegularReports);
        domain.IsMonitored = false;
        Assert.False(DomainIntentProfileResolver.Resolve(domain).ExpectRegularReports);
    }

    [Fact]
    public void ParkedDomainDoesNotGetMissingReportAdviceInClientViews()
    {
        var domain = new Domain
        {
            Name = "example.com", IsMonitored = true, FirstSeenUtc = Now.AddDays(-20),
            DmarcPolicy = DmarcPolicyLevel.Reject, IntentProfile = DomainIntentProfile.Parked
        };
        var status = PortalStatus.For(domain, false, []);
        Assert.Equal(PortalHealth.NoReportsYet, status.Health);
        Assert.Contains(PortalStatus.NoReportsExpectedReason, status.Reasons);
        Assert.DoesNotContain(ClientReportNextSteps.For([domain], []), step => step.Contains("No DMARC reports arrived"));
    }

    [Fact]
    public void ApiReportsEffectiveIntentRatherThanOnlyMonitoring()
    {
        var domain = new Domain
        {
            Name = "example.com", IsMonitored = true,
            Groups = [new Group { Name = "A", IntentProfile = DomainIntentProfile.Alias }]
        };
        var result = ApiMailExpectations.From(domain);
        Assert.False(result.ExpectRegularReports);
        Assert.Equal("Alias", result.IntentProfile);
        Assert.Equal("group", result.IntentProfileSource);
        domain.Groups.Add(new Group { Name = "B", IntentProfile = DomainIntentProfile.Active });
        result = ApiMailExpectations.From(domain);
        Assert.Null(result.IntentProfile);
        Assert.Equal("conflict", result.IntentProfileSource);
        Assert.True(result.ExpectRegularReports);
    }
}
