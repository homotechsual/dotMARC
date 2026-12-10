using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Notifications;
using Xunit;

namespace DotMarc.Tests.Baselines;

public sealed class BaselineSecurityScoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly DnsRecordSettings Reject = new() { TargetDmarcPolicy = DmarcPolicyLevel.Reject };

    private static Domain Domain(int id) => new()
    {
        Id = id, Name = $"domain-{id}.example", IsMonitored = true, RequireDmarcReporting = false,
        DmarcPolicy = DmarcPolicyLevel.Reject, DmarcCheckStatus = DmarcCheckStatus.Ok, DmarcCheckedUtc = Now
    };

    [Fact]
    public void ScoreUsesOnlyDistinctMonitoredDomainsAndKeepsUnknownInDenominator()
    {
        var healthy = Domain(1);
        var failing = Domain(2);
        failing.DmarcPolicy = DmarcPolicyLevel.None;
        var unknown = Domain(3);
        unknown.DmarcCheckedUtc = null;
        var unmonitored = Domain(4);
        unmonitored.IsMonitored = false;
        var score = BaselineSecurityScore.Build([healthy, healthy, failing, unknown, unmonitored], Reject, Now, null);
        Assert.Equal(3, score.Total);
        Assert.Equal(1, score.Passing);
        Assert.Equal(1d / 3, score.Percentage);
        Assert.Equal(DomainHealth.Healthy, score.Domains.Single(row => row.Domain.Id == 1).Health);
        Assert.Equal(DomainHealth.OneIssue, score.Domains.Single(row => row.Domain.Id == 2).Health);
        Assert.Equal(DomainHealth.NeedsChecking, score.Domains.Single(row => row.Domain.Id == 3).Health);
    }

    [Fact]
    public void EmptyAndUnassessedDomainsNeverProduceAFalsePassingScore()
    {
        var empty = BaselineSecurityScore.Build([], Reject, Now, null);
        Assert.Null(empty.Percentage);
        var score = BaselineSecurityScore.Build([Domain(1)], new(), Now, null);
        var assessment = Assert.Single(score.Domains);
        Assert.Empty(assessment.Checks);
        Assert.True(assessment.NeedsChecking);
        Assert.Equal(DomainHealth.NeedsChecking, assessment.Health);
        Assert.Equal(0, score.Passing);
    }

    [Fact]
    public void MixedFailuresAndUnknownsAreCountedAsDistinctChecksAndFlaggedForVerification()
    {
        var domain = Domain(1);
        domain.DmarcPolicy = DmarcPolicyLevel.None;
        domain.SendingProhibited = true;
        domain.ReceivingProhibited = true;
        domain.SpfCheckStatus = SpfCheckStatus.Ok;
        domain.SpfCheckedUtc = Now;
        domain.MxCheckStatus = MxCheckStatus.NotChecked;
        var assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains);
        Assert.Equal(2, assessment.Issues);
        Assert.True(assessment.NeedsChecking);
        Assert.Equal(DomainHealth.MultipleIssues, assessment.Health);
        Assert.Equal(BaselineDriftState.Unknown, assessment.Checks.Single(check => check.Item == "MX").State);
    }

    [Fact]
    public void NoMailDomainsUseTheirBaselineAndDoNotRequireReceivingOrSendingServices()
    {
        var domain = Domain(1);
        domain.DomainBaseline = new DomainBaseline { Name = "Parked", SendingProhibited = true, ReceivingProhibited = true };
        domain.SpfCheckStatus = SpfCheckStatus.NullSpf;
        domain.SpfCheckedUtc = Now;
        domain.MxCheckStatus = MxCheckStatus.NullMx;
        domain.MxCheckedUtc = Now;
        domain.DkimSelectors = ["old"];
        domain.DkimCheckStatus = DkimCheckStatus.NoSendingKeys;
        domain.DkimCheckedUtc = Now;
        domain.MtaStsEnabled = true;
        domain.MtaStsStatus = MtaStsStatus.Failed;
        var assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains);
        Assert.Equal(DomainHealth.Healthy, assessment.Health);
        Assert.DoesNotContain(assessment.Checks, check => check.Item is "MTA-STS hosting" or "TLS reporting");
        domain.DkimCheckStatus = DkimCheckStatus.UnexpectedSendingKey;
        assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains);
        Assert.Equal(DomainHealth.OneIssue, assessment.Health);
    }

    [Fact]
    public void GroupConflictsRemainUnknownAndDomainOverrideWins()
    {
        var domain = Domain(1);
        domain.Groups =
        [
            new Group { Name = "A", DomainBaseline = new DomainBaseline { Name = "No sending", SendingProhibited = true } },
            new Group { Name = "B", DomainBaseline = new DomainBaseline { Name = "Sending allowed", SendingProhibited = false } }
        ];
        var assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains);
        Assert.Equal(BaselineDriftState.Conflict, assessment.Checks.Single(check => check.Item == "SPF").State);
        Assert.Equal(DomainHealth.NeedsChecking, assessment.Health);
        domain.SendingProhibitedOverride = true;
        domain.SpfCheckStatus = SpfCheckStatus.NullSpf;
        domain.SpfCheckedUtc = Now;
        Assert.Equal(DomainHealth.Healthy, Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains).Health);
    }

    [Fact]
    public void ConfiguredChecksNeedFreshEvidenceAndLaterFailureOverridesSuccess()
    {
        var domain = Domain(1);
        domain.DkimSelectors = ["selector"];
        domain.DkimCheckStatus = DkimCheckStatus.Ok;
        domain.DkimCheckedUtc = Now - BaselineDrift.ObservationLifetime;
        domain.MtaStsEnabled = true;
        domain.MtaStsStatus = MtaStsStatus.Active;
        domain.MtaStsCheckedUtc = Now;
        domain.TlsrptCheckStatus = TlsrptCheckStatus.Ok;
        domain.TlsrptCheckedUtc = Now;
        Assert.Equal(DomainHealth.Healthy, Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains).Health);
        domain.DkimCheckedUtc -= TimeSpan.FromTicks(1);
        domain.MtaStsCheckFailedUtc = Now.AddMinutes(1);
        domain.TlsrptCheckFailedUtc = Now.AddMinutes(1);
        var assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains);
        Assert.Equal(BaselineDriftState.Stale, assessment.Checks.Single(check => check.Item == "DKIM selectors").State);
        Assert.Equal(BaselineDriftState.LookupFailed, assessment.Checks.Single(check => check.Item == "MTA-STS hosting").State);
        Assert.Equal(BaselineDriftState.LookupFailed, assessment.Checks.Single(check => check.Item == "TLS reporting").State);
        Assert.Equal(DomainHealth.NeedsChecking, assessment.Health);
    }

    [Fact]
    public void InheritedDkimAndRecordIntentRequireObservedCompliance()
    {
        var domain = Domain(1);
        domain.Groups = [new Group { Name = "Client", DkimSelectors = ["selector"],
            DmarcRecordOverridesJson = DmarcRecordOverrides.ParseInput("adkim=s") }];
        domain.DmarcCheckedUtc = null;
        domain.DkimCheckedUtc = null;
        Assert.Equal(DomainHealth.NeedsChecking, Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains).Health);
        domain.DmarcCheckedUtc = Now;
        domain.DmarcRecords = ["v=DMARC1; p=reject; adkim=r"];
        domain.DkimCheckedUtc = Now;
        domain.DkimCheckStatus = DkimCheckStatus.Missing;
        Assert.Equal(DomainHealth.MultipleIssues, Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains).Health);
        domain.DmarcRecords = ["v=DMARC1; p=reject; adkim=s"];
        domain.DkimCheckStatus = DkimCheckStatus.Ok;
        Assert.Equal(DomainHealth.Healthy, Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, null).Domains).Health);
    }

    [Fact]
    public void RequiredReportingNeedsCurrentDestinationAndAuthorizationEvidence()
    {
        var domain = Domain(1);
        domain.RequireDmarcReporting = true;
        domain.DmarcRecords = ["v=DMARC1; p=reject; rua=mailto:reports@example.net"];
        domain.DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.Ok;
        domain.DmarcAuthorizationCheckedUtc = Now.AddMinutes(-1);
        var assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, "reports@example.net").Domains);
        Assert.Equal(BaselineDriftState.Unknown, assessment.Checks.Single(check => check.Item == "DMARC reporting authorization").State);
        domain.DmarcAuthorizationCheckedUtc = Now;
        Assert.Equal(DomainHealth.Healthy, Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, "reports@example.net").Domains).Health);
        domain.DmarcAuthorizationCheckFailedUtc = Now.AddMinutes(1);
        assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, "reports@example.net").Domains);
        Assert.Equal(BaselineDriftState.LookupFailed, assessment.Checks.Single(check => check.Item == "DMARC reporting authorization").State);
        Assert.True(assessment.NeedsChecking);
        assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, "other@example.net").Domains);
        Assert.Equal(DomainHealth.OneIssue, assessment.Health);
    }

    [Fact]
    public void AggregateAuthorizationFailureDoesNotBlameARequiredMailboxWhenOtherRecipientsWereChecked()
    {
        var domain = Domain(1);
        domain.RequireDmarcReporting = true;
        domain.DmarcRecords = ["v=DMARC1; p=reject; rua=mailto:reports@example.net,mailto:other@example.org"];
        domain.DmarcAuthorizationCheckedUtc = Now;
        domain.DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.Missing;
        var assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, "reports@example.net").Domains);
        Assert.Equal(DomainHealth.NeedsChecking, assessment.Health);
        Assert.Equal(BaselineDriftState.Unknown, assessment.Checks.Single(check => check.Item == "DMARC reporting authorization").State);
        domain.DmarcRecords = ["v=DMARC1; p=reject; rua=mailto:reports@example.net"];
        assessment = Assert.Single(BaselineSecurityScore.Build([domain], Reject, Now, "reports@example.net").Domains);
        Assert.Equal(DomainHealth.OneIssue, assessment.Health);
    }
}
