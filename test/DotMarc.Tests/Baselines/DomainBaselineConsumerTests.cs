using DotMarc.Api;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Portal;
using Xunit;

namespace DotMarc.Tests.Baselines;

public sealed class DomainBaselineConsumerTests
{
    [Fact]
    public void GroupBaselineControlsAlertsAndDnsHealthWithoutChangingMonitoring()
    {
        var domain = new Domain
        {
            Name = "example.com", IsMonitored = true, FirstSeenUtc = DateTimeOffset.UtcNow.AddDays(-10),
            SpfCheckStatus = SpfCheckStatus.Ok, MxCheckStatus = MxCheckStatus.Ok,
            Groups = [new Group
            {
                Name = "Parked", DomainBaseline = new DomainBaseline
                {
                    Name = "No mail", SendingProhibited = true, ReceivingProhibited = true, ExpectRegularReports = false
                }
            }]
        };

        Assert.False(MissingReportCheck.IsOverdue(domain, 3, DateTimeOffset.UtcNow));
        Assert.Equal(DnsCheckHealth.Failing, DnsHealthChecks.For(DnsHealthItems.Spf).Health(domain));
        Assert.Equal(DnsCheckHealth.Failing, DnsHealthChecks.For(DnsHealthItems.Mx).Health(domain));
        Assert.True(domain.IsMonitored);
        Assert.True(ApiMailExpectations.From(domain).SendingProhibited);
    }

    [Fact]
    public void ConflictingGroupsExposeUnknownAndKeepLegacyOperationalValue()
    {
        var domain = new Domain
        {
            Name = "example.com", IsMonitored = true,
            Groups =
            [
                new Group { Name = "One", DomainBaseline = new DomainBaseline { Name = "No sending", SendingProhibited = true } },
                new Group { Name = "Two", DomainBaseline = new DomainBaseline { Name = "Sending", SendingProhibited = false } }
            ]
        };

        var api = ApiMailExpectations.From(domain);
        Assert.False(api.SendingProhibited);
        Assert.NotNull(api.BaselineExpectations);
        Assert.Null(api.BaselineExpectations.SendingProhibited.Value);
        Assert.Equal("Conflict", api.BaselineExpectations.SendingProhibited.Source);
        Assert.Equal(PortalHealth.NeedsAttention, PortalStatus.For(domain, false, []).Health);

        domain.SendingProhibitedOverride = true;
        api = ApiMailExpectations.From(domain);
        Assert.True(api.SendingProhibited);
        Assert.Equal(true, api.BaselineExpectations!.SendingProhibited.Value);
    }
}
