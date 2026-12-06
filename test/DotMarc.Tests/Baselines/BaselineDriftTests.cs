using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Notifications;
using Xunit;

namespace DotMarc.Tests.Baselines;

public sealed class BaselineDriftTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly DnsRecordSettings Reject = new() { TargetDmarcPolicy = DmarcPolicyLevel.Reject };

    [Theory]
    [InlineData(DmarcPolicyLevel.None, BaselineDriftState.Differs)]
    [InlineData(DmarcPolicyLevel.Quarantine, BaselineDriftState.Differs)]
    [InlineData(DmarcPolicyLevel.Reject, BaselineDriftState.Meets)]
    public void DmarcComparisonUsesMinimumStrength(DmarcPolicyLevel policy, BaselineDriftState expected)
    {
        var domain = new Domain { Name = "example.com", RequireDmarcReporting = false, DmarcCheckStatus = DmarcCheckStatus.Ok,
            DmarcCheckedUtc = Now, DmarcPolicy = policy };
        var check = Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now));
        Assert.Equal(expected, check.State);
        Assert.Equal($"p={policy.ToString().ToLowerInvariant()}", check.Observed);
    }

    [Fact]
    public void MissingInvalidUnknownAndStaleObservationsStayDistinct()
    {
        var domain = new Domain { Name = "example.com", RequireDmarcReporting = false, DmarcCheckStatus = DmarcCheckStatus.MissingOwnRecord, DmarcCheckedUtc = Now };
        Assert.Equal(BaselineDriftState.Missing, Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now)).State);
        domain.DmarcCheckStatus = DmarcCheckStatus.Misconfigured;
        domain.DmarcPolicy = DmarcPolicyLevel.Reject;
        domain.DmarcProblems = ["RepeatedTag:p"];
        Assert.Equal(BaselineDriftState.Invalid, Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now)).State);
        domain.DmarcCheckedUtc = null;
        Assert.Equal(BaselineDriftState.Unknown, Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now)).State);
        domain.DmarcCheckedUtc = Now - BaselineDrift.ObservationLifetime - TimeSpan.FromTicks(1);
        Assert.Equal(BaselineDriftState.Stale, Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now)).State);
    }

    [Fact]
    public void NoSendingAndReceivingCompareNullRecordsWithoutInferringIntentFromDns()
    {
        var domain = new Domain { Name = "example.com", RequireDmarcReporting = false, SendingProhibitedOverride = true, ReceivingProhibitedOverride = true,
            SpfCheckStatus = SpfCheckStatus.NullSpf, SpfCheckedUtc = Now, MxCheckStatus = MxCheckStatus.Ok, MxCheckedUtc = Now };
        var checks = BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now);
        Assert.Equal(BaselineDriftState.Meets, checks.Single(check => check.Item == "SPF").State);
        Assert.Equal(BaselineDriftState.Differs, checks.Single(check => check.Item == "MX").State);
        domain.SendingProhibitedOverride = false;
        domain.ReceivingProhibitedOverride = false;
        Assert.Empty(BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now));
    }

    [Fact]
    public void RequiredReportingUsesCurrentMailboxAndStoredRecord()
    {
        var domain = new Domain { Name = "example.com", DmarcCheckStatus = DmarcCheckStatus.Ok, DmarcCheckedUtc = Now,
            DmarcRecords = ["v=DMARC1; p=reject; rua=mailto:reports@example.net"] };
        var settings = new DnsRecordSettings();
        Assert.Equal(BaselineDriftState.Meets, Assert.Single(BaselineDrift.Evaluate(domain, settings, Now, "REPORTS@example.net")).State);
        Assert.Equal(BaselineDriftState.Differs, Assert.Single(BaselineDrift.Evaluate(domain, settings, Now, "new@example.net")).State);
        Assert.Equal(BaselineDriftState.Unknown, Assert.Single(BaselineDrift.Evaluate(domain, settings, Now)).State);
        domain.DmarcRecords.Clear();
        Assert.Equal(BaselineDriftState.Unknown, Assert.Single(BaselineDrift.Evaluate(domain, settings, Now, "reports@example.net")).State);
    }

    [Fact]
    public void RecordOverridesUseVerifiedObservationsAndReportGroupConflicts()
    {
        var domain = new Domain { Name = "example.com", RequireDmarcReporting = false,
            DmarcRecordOverridesJson = DmarcRecordOverrides.ParseInput("adkim=s\n-ruf"),
            DmarcCheckStatus = DmarcCheckStatus.Ok, DmarcCheckedUtc = Now,
            DmarcRecords = ["v=DMARC1; p=reject; adkim=r; ruf=mailto:old@example.net"] };
        var checks = BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now);
        Assert.All(checks, check => Assert.Equal(BaselineDriftState.Differs, check.State));
        domain.DmarcRecords = ["v=DMARC1; p=reject; adkim=s"];
        Assert.All(BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now), check => Assert.Equal(BaselineDriftState.Meets, check.State));
        domain.DmarcCheckedUtc = null;
        Assert.All(BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now), check => Assert.Equal(BaselineDriftState.Unknown, check.State));
        domain.DmarcRecordOverridesJson = null;
        domain.Groups = [
            new() { Name = "one", DmarcRecordOverridesJson = DmarcRecordOverrides.ParseInput("adkim=s") },
            new() { Name = "two", DmarcRecordOverridesJson = DmarcRecordOverrides.ParseInput("adkim=r") }
        ];
        Assert.Equal(BaselineDriftState.Conflict, Assert.Single(BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now)).State);
    }

    [Theory]
    [InlineData("p=reject")]
    [InlineData("adkim=invalid")]
    [InlineData("adkim=s\nadkim=r")]
    [InlineData("rua=not-a-mailto-address")]
    public void InvalidRecordOverridesAreRejected(string input) =>
        Assert.Throws<ArgumentException>(() => DmarcRecordOverrides.ParseInput(input));

    [Fact]
    public void LatestFailureIsDistinctFromUnknownAndStale_AndDoesNotEraseObservation()
    {
        var domain = new Domain { Name = "example.com", RequireDmarcReporting = false,
            DmarcCheckStatus = DmarcCheckStatus.Ok, DmarcPolicy = DmarcPolicyLevel.Reject,
            DmarcCheckedUtc = Now - TimeSpan.FromDays(3), DmarcCheckFailedUtc = Now - TimeSpan.FromMinutes(2) };
        var check = Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now));
        Assert.Equal(BaselineDriftState.LookupFailed, check.State);
        Assert.Equal("p=reject", check.Observed);
        Assert.Equal(domain.DmarcCheckedUtc, check.CheckedUtc);
        domain.DmarcCheckedUtc = Now;
        Assert.Equal(BaselineDriftState.Meets, Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now)).State);
    }

    [Fact]
    public void ConflictingGroupExpectationsAreNotReportedAsCompliance()
    {
        var domain = new Domain { Name = "example.com", RequireDmarcReporting = false,
            Groups = [
                new Group { Name = "A", DomainBaseline = new DomainBaseline { Name = "No sending", SendingProhibited = true } },
                new Group { Name = "B", DomainBaseline = new DomainBaseline { Name = "Sending allowed", SendingProhibited = false } }
            ] };
        var check = Assert.Single(BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now));
        Assert.Equal(BaselineDriftState.Conflict, check.State);
        domain.SendingProhibitedOverride = true;
        Assert.Equal(BaselineDriftState.Unknown, Assert.Single(BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now)).State);
    }

    [Fact]
    public void DmarcUsesPolicyDefaultsAndShowsNonexistentSubdomainWeakening()
    {
        var domain = new Domain { Name = "example.com", RequireDmarcReporting = false,
            DmarcCheckStatus = DmarcCheckStatus.Ok, DmarcCheckedUtc = Now,
            DmarcPolicy = DmarcPolicyLevel.Reject };
        Assert.Equal(BaselineDriftState.Meets, Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now)).State);
        domain.DmarcNonExistentSubdomainPolicy = DmarcPolicyLevel.None;
        var check = Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now));
        Assert.Equal(BaselineDriftState.Differs, check.State);
        Assert.Contains("np=none", check.Observed);
        Assert.Contains("np", check.Detail);
    }

    [Fact]
    public void ObservationRemainsFreshAtTheLifetimeBoundary()
    {
        var domain = new Domain { Name = "example.com", RequireDmarcReporting = false,
            DmarcCheckStatus = DmarcCheckStatus.Ok, DmarcPolicy = DmarcPolicyLevel.Reject,
            DmarcCheckedUtc = Now - BaselineDrift.ObservationLifetime };
        Assert.Equal(BaselineDriftState.Meets, Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now)).State);
        domain.DmarcCheckedUtc -= TimeSpan.FromTicks(1);
        Assert.Equal(BaselineDriftState.Stale, Assert.Single(BaselineDrift.Evaluate(domain, Reject, Now)).State);
    }

    [Theory]
    [InlineData("v=DMARC1; p=reject; rua=reports@example.net", BaselineDriftState.Invalid)]
    [InlineData("v=DMARC1; p=reject; rua=mailto:a@example.net,mailto:b@example.net,mailto:reports@example.net", BaselineDriftState.Differs)]
    public void ReportingDetectsInvalidAndOversizedDestinationLists(string record, BaselineDriftState expected)
    {
        var domain = new Domain { Name = "example.com", DmarcCheckStatus = DmarcCheckStatus.Ok,
            DmarcCheckedUtc = Now, DmarcRecords = [record] };
        Assert.Equal(expected, Assert.Single(BaselineDrift.Evaluate(domain, new DnsRecordSettings(), Now, "reports@example.net")).State);
    }
}
