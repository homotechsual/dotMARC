using DotMarc.Data;
using DotMarc.Reporting;
using Xunit;

namespace DotMarc.Tests.Reporting;

public class DomainStatisticsTests
{
    private static Report ReportWith(params ReportRecord[] records)
    {
        var report = new Report
        {
            ReportingOrg = "google.com",
            ReportId = Guid.NewGuid().ToString(),
            DateRangeBeginUtc = DateTimeOffset.UtcNow.AddDays(-1),
            DateRangeEndUtc = DateTimeOffset.UtcNow,
            RawXml = "<feedback/>",
            ReceivedUtc = DateTimeOffset.UtcNow
        };
        report.Records.AddRange(records);
        return report;
    }

    private static ReportRecord Record(string sourceIp, int count, AuthResult spf, AuthResult dkim, DispositionResult disposition = DispositionResult.None) =>
        new()
        {
            SourceIp = sourceIp,
            MessageCount = count,
            SpfResult = spf,
            DkimResult = dkim,
            Disposition = disposition,
            HeaderFrom = "contoso.io"
        };

    [Fact]
    public void GetPassRate_ReturnsNull_WhenNoVolumeInWindow()
    {
        Assert.Null(DomainStatistics.GetPassRate([]));
    }

    [Fact]
    public void GetPassRate_IsVolumeWeighted_NotRecordAveraged()
    {
        // One record with 90 passing messages, one with 10 failing: record-averaging would give
        // 50%, volume-weighting gives 90%.
        var report = ReportWith(
            Record("198.51.100.1", 90, AuthResult.Pass, AuthResult.Pass),
            Record("198.51.100.2", 10, AuthResult.Fail, AuthResult.Fail));

        var rate = DomainStatistics.GetPassRate([report]);

        Assert.Equal(0.9, rate);
    }

    [Fact]
    public void GetOverallPassRate_WeightsAcrossDomainsByVolume_NotByAveragingDomainRates()
    {
        // Domain A: 100% pass rate on 10 messages. Domain B: 0% pass rate on 990 messages.
        // Equal-weighting the two domain rates gives 50%; volume-weighting gives 1%.
        var domainA = ReportWith(Record("198.51.100.1", 10, AuthResult.Pass, AuthResult.Pass));
        var domainB = ReportWith(Record("198.51.100.2", 990, AuthResult.Fail, AuthResult.Fail));

        var overall = DomainStatistics.GetOverallPassRate([[domainA], [domainB]]);

        Assert.Equal(0.01, overall, precision: 3);
    }

    [Fact]
    public void GetOverallPassRate_ReturnsZero_WhenNoVolumeAnywhere()
    {
        Assert.Equal(0, DomainStatistics.GetOverallPassRate([]));
    }

    [Fact]
    public void GetSourceAggregates_SumsVolumePerSource()
    {
        var reportA = ReportWith(Record("198.51.100.1", 5, AuthResult.Pass, AuthResult.Pass));
        var reportB = ReportWith(Record("198.51.100.1", 7, AuthResult.Pass, AuthResult.Pass));

        var aggregates = DomainStatistics.GetSourceAggregates([reportA, reportB]);

        var source = Assert.Single(aggregates);
        Assert.Equal("198.51.100.1", source.SourceIp);
        Assert.Equal(12, source.Volume);
    }

    [Fact]
    public void GetSourceAggregates_CombinesAuthResults_AsPassIfAnyRecordPassed()
    {
        var reportA = ReportWith(Record("198.51.100.1", 5, AuthResult.Fail, AuthResult.Fail));
        var reportB = ReportWith(Record("198.51.100.1", 5, AuthResult.Pass, AuthResult.Pass));

        var source = Assert.Single(DomainStatistics.GetSourceAggregates([reportA, reportB]));

        Assert.Equal(AuthResult.Pass, source.SpfResult);
        Assert.Equal(AuthResult.Pass, source.DkimResult);
    }

    [Fact]
    public void GetSourceAggregates_CombinesDisposition_AsMostSevereSeen()
    {
        var reportA = ReportWith(Record("198.51.100.1", 5, AuthResult.Pass, AuthResult.Pass, DispositionResult.None));
        var reportB = ReportWith(Record("198.51.100.1", 5, AuthResult.Fail, AuthResult.Fail, DispositionResult.Quarantine));
        var reportC = ReportWith(Record("198.51.100.1", 5, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject));

        var source = Assert.Single(DomainStatistics.GetSourceAggregates([reportA, reportB, reportC]));

        Assert.Equal(DispositionResult.Reject, source.Disposition);
    }

    [Fact]
    public void GetSourceAggregates_KeepsDifferentSourcesSeparate()
    {
        var report = ReportWith(
            Record("198.51.100.1", 5, AuthResult.Pass, AuthResult.Pass),
            Record("198.51.100.2", 3, AuthResult.Fail, AuthResult.Fail));

        var aggregates = DomainStatistics.GetSourceAggregates([report]);

        Assert.Equal(2, aggregates.Count);
    }

    [Fact]
    public void GetSourceAggregates_CombinesOverrideReasonsAndAuthDetails_AcrossASourcesRecordsInWindow()
    {
        var recordA = Record("203.0.113.70", 5, AuthResult.Fail, AuthResult.Pass, DispositionResult.Quarantine);
        recordA.OverrideReasons.Add(new ReportRecordPolicyOverrideReason { Type = DmarcPolicyOverrideType.LocalPolicy });
        recordA.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Spf, Domain = "envelope.contoso.io", Result = DmarcMechanismResult.Fail });

        var recordB = Record("203.0.113.70", 3, AuthResult.Fail, AuthResult.Pass, DispositionResult.Quarantine);
        recordB.OverrideReasons.Add(new ReportRecordPolicyOverrideReason { Type = DmarcPolicyOverrideType.LocalPolicy }); // same type as recordA - must not duplicate
        recordB.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Dkim, Domain = "contoso.io", Result = DmarcMechanismResult.Pass, Selector = "default" });

        var report = ReportWith(recordA, recordB);

        var aggregates = DomainStatistics.GetSourceAggregates([report]);

        var source = aggregates.Single();
        Assert.Equal(8, source.Volume);
        Assert.Equal([DmarcPolicyOverrideType.LocalPolicy], source.OverrideReasonTypes);
        Assert.Equal(2, source.AuthDetails.Count);
        Assert.Contains(source.AuthDetails, d => d.Mechanism == DmarcAuthMechanism.Spf && d.Domain == "envelope.contoso.io" && d.Result == DmarcMechanismResult.Fail);
        Assert.Contains(source.AuthDetails, d => d.Mechanism == DmarcAuthMechanism.Dkim && d.Domain == "contoso.io" && d.Result == DmarcMechanismResult.Pass);
    }

    [Fact]
    public void GetSourceAggregates_ReturnsEmptyReasonsAndAuthDetails_WhenTheSourceHasNone()
    {
        var report = ReportWith(Record("198.51.100.50", 1, AuthResult.Pass, AuthResult.Pass));

        var source = DomainStatistics.GetSourceAggregates([report]).Single();

        Assert.Empty(source.OverrideReasonTypes);
        Assert.Empty(source.AuthDetails);
    }

    [Fact]
    public void GetSourceAggregates_InferredReason_NamesAKnownEmailServiceProvider_WhenAuthDetailDomainMatches()
    {
        var record = Record("198.51.100.75", 9, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject);
        record.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Spf, Domain = "bounce.sendgrid.net", Result = DmarcMechanismResult.Pass });
        var report = ReportWith(record);

        var source = DomainStatistics.GetSourceAggregates([report]).Single();

        Assert.Contains("SendGrid", source.InferredReason);
    }

    [Fact]
    public void ForwarderInferenceKeepsEvidenceButReplacesOriginalSenderAdvice()
    {
        var record = Record("198.51.100.75", 9, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject);
        record.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Spf, Domain = "example.com", Result = DmarcMechanismResult.Fail });
        var source = Assert.Single(DomainStatistics.GetSourceAggregates([ReportWith(record)]));
        Assert.Contains("add its IP", source.InferredReason);
        Assert.Contains("SPF: failed", source.ForwarderInferredReason);
        Assert.Contains("do not add the forwarding IP to SPF", source.ForwarderInferredReason);
        Assert.Equal((AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject), (source.SpfResult, source.DkimResult, source.Disposition));
    }

    [Fact]
    public void GetSourceAggregates_InferredReason_NamesAGoogleSender_WhichTheOldSuffixListMissed()
    {
        var record = Record("198.51.100.76", 9, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject);
        record.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Dkim, Domain = "mail.google.com", Result = DmarcMechanismResult.Pass });
        var report = ReportWith(record);

        var source = DomainStatistics.GetSourceAggregates([report]).Single();

        Assert.Contains("Google Workspace", source.InferredReason);
    }

    [Fact]
    public void GetSourceDailyVolumes_BucketsVolumeByDayAcrossTheTrendWindow()
    {
        var now = new DateTimeOffset(2026, 9, 24, 12, 0, 0, TimeSpan.Zero);
        var reportToday = ReportWith(Record("198.51.100.80", 10, AuthResult.Pass, AuthResult.Pass));
        reportToday.ReceivedUtc = now;
        var reportTwoDaysAgo = ReportWith(Record("198.51.100.80", 4, AuthResult.Pass, AuthResult.Pass));
        reportTwoDaysAgo.ReceivedUtc = now.AddDays(-2);

        var volumes = DomainStatistics.GetSourceDailyVolumes([reportToday, reportTwoDaysAgo], trendDays: 3, nowUtc: now);

        Assert.Equal([4, 0, 10], volumes["198.51.100.80"]);
    }

    [Fact]
    public void GetWindowCutoffUtc_Is30DaysBeforeNow()
    {
        var now = new DateTimeOffset(2026, 8, 10, 0, 0, 0, TimeSpan.Zero);

        var cutoff = DomainStatistics.GetWindowCutoffUtc(now);

        Assert.Equal(now.AddDays(-30), cutoff);
    }

    [Fact]
    public void GetReasonBreakdown_ExcludesNoneDispositionRecords()
    {
        var report = ReportWith(Record("198.51.100.60", 100, AuthResult.Pass, AuthResult.Pass, DispositionResult.None));

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(0, breakdown.Total);
    }

    [Fact]
    public void GetReasonBreakdown_BucketsARejectWithNoReasonAsNoReasonGiven()
    {
        var report = ReportWith(Record("198.51.100.61", 50, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject));

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(50, breakdown.NoReasonGiven);
        Assert.Equal(0, breakdown.BenignOverride);
    }

    [Fact]
    public void GetReasonBreakdown_BucketsATrustedForwarderReasonAsBenignOverride()
    {
        var record = Record("198.51.100.62", 30, AuthResult.Fail, AuthResult.Pass, DispositionResult.Quarantine);
        record.OverrideReasons.Add(new ReportRecordPolicyOverrideReason { Type = DmarcPolicyOverrideType.TrustedForwarder });
        var report = ReportWith(record);

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(30, breakdown.BenignOverride);
    }

    [Fact]
    public void GetReasonBreakdown_PrefersBenignOverLocalPolicy_WhenARecordHasBoth()
    {
        var record = Record("198.51.100.63", 20, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject);
        record.OverrideReasons.Add(new ReportRecordPolicyOverrideReason { Type = DmarcPolicyOverrideType.LocalPolicy });
        record.OverrideReasons.Add(new ReportRecordPolicyOverrideReason { Type = DmarcPolicyOverrideType.MailingList });
        var report = ReportWith(record);

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(20, breakdown.BenignOverride);
        Assert.Equal(0, breakdown.LocalPolicy);
    }

    [Fact]
    public void GetReasonBreakdown_BucketsAnOtherOnlyReasonAsOther()
    {
        var record = Record("198.51.100.64", 15, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject);
        record.OverrideReasons.Add(new ReportRecordPolicyOverrideReason { Type = DmarcPolicyOverrideType.Other });
        var report = ReportWith(record);

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(15, breakdown.Other);
    }

    [Fact]
    public void GetReasonBreakdown_MultiDomainOverload_SumsAcrossDomains()
    {
        var domainA = ReportWith(Record("198.51.100.65", 10, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject));
        var domainB = ReportWith(Record("198.51.100.66", 40, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject));

        var breakdown = DomainStatistics.GetReasonBreakdown([[domainA], [domainB]]);

        Assert.Equal(50, breakdown.NoReasonGiven);
        Assert.Equal(50, breakdown.Total);
    }

    [Fact]
    public void GetReasonBreakdown_BucketsAsInferredSpfFailure_WhenOnlySpfHasAnyAuthDetail()
    {
        var record = Record("198.51.100.70", 12, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject);
        record.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Spf, Domain = "contoso.io", Result = DmarcMechanismResult.Fail });
        var report = ReportWith(record);

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(12, breakdown.InferredSpfFailure);
        Assert.Equal(0, breakdown.InferredDkimFailure);
        Assert.Equal(0, breakdown.InferredBothFailure);
        Assert.Equal(0, breakdown.NoReasonGiven);
    }

    [Fact]
    public void GetReasonBreakdown_BucketsAsInferredDkimFailure_WhenOnlyDkimHasAnyAuthDetail()
    {
        var record = Record("198.51.100.71", 8, AuthResult.Fail, AuthResult.Fail, DispositionResult.Quarantine);
        record.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Dkim, Domain = "contoso.io", Result = DmarcMechanismResult.Fail, Selector = "default" });
        var report = ReportWith(record);

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(8, breakdown.InferredDkimFailure);
        Assert.Equal(0, breakdown.InferredSpfFailure);
    }

    [Fact]
    public void GetReasonBreakdown_BucketsAsInferredBothFailure_WhenBothMechanismsFailed()
    {
        var record = Record("198.51.100.72", 5, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject);
        record.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Spf, Domain = "bad.example", Result = DmarcMechanismResult.Fail });
        record.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Dkim, Domain = "bad.example", Result = DmarcMechanismResult.Fail });
        var report = ReportWith(record);

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(5, breakdown.InferredBothFailure);
    }

    [Fact]
    public void GetReasonBreakdown_BucketsAsInferredBothFailure_WhenAMechanismPassedButIsMisaligned()
    {
        var record = Record("198.51.100.73", 7, AuthResult.Fail, AuthResult.Fail, DispositionResult.Reject);
        record.AuthDetails.Add(new ReportRecordAuthDetail { Mechanism = DmarcAuthMechanism.Spf, Domain = "esp.example", Result = DmarcMechanismResult.Pass });
        var report = ReportWith(record);

        var breakdown = DomainStatistics.GetReasonBreakdown([report]);

        Assert.Equal(7, breakdown.InferredBothFailure);
    }
}
