using DotMarc.Data;
using DotMarc.Reporting;
using Xunit;

namespace DotMarc.Tests.Reporting;

public sealed class ReturnPathEvidenceTests
{
    [Fact]
    public void SeparatesRawAuthenticationFromReceiverAlignmentAndDeduplicatesWithinARow()
    {
        var domain = new Domain { Name = "seren.example", SpfCheckStatus = SpfCheckStatus.NullSpf,
            Reports = [Report(new ReportRecord
            {
                SourceIp = "192.0.2.1", MessageCount = 12, HeaderFrom = "seren.example",
                SpfResult = AuthResult.Fail, DkimResult = AuthResult.Pass,
                AuthDetails = [Detail("mailer.seren.example", "MFrom"), Detail("MAILER.seren.example.", "mfrom"),
                    Detail("helo.seren.example", "Helo"), Detail("unknown.seren.example", null)]
            })] };
        var route = Assert.Single(ReturnPathEvidence.Build(domain));
        Assert.Equal("mailer.seren.example", route.Name);
        Assert.True(route.IsSubdomain);
        Assert.Equal(12, route.Messages);
        Assert.Equal(12, route.RawSpfPass);
        Assert.Equal(0, route.AlignedSpfPass);
        Assert.Equal(12, route.AlignedDkimPass);
        Assert.Equal(0, route.DmarcFailed);
        Assert.False(domain.SendingProhibited);
    }

    [Fact]
    public void OnlyChecksMostRecentDescendantNamesNotSuffixLookalikesOrExternalDomains()
    {
        var domain = new Domain { Name = "example.com" };
        foreach (var name in Enumerable.Range(0, 55).Select(index => $"bounce{index}.example.com")
            .Concat(["example.com", "notexample.com", "example.com.attacker.test", "esp.test", "bad host"]))
            domain.Reports.Add(Report(new ReportRecord { SourceIp = "192.0.2.1", HeaderFrom = "example.com",
                MessageCount = 1, AuthDetails = [Detail(name, "mfrom")] }));
        var checkable = ReturnPathEvidence.Checkable(domain).ToList();
        Assert.Equal(50, checkable.Count);
        Assert.All(checkable, route => Assert.EndsWith(".example.com", route.Name));
        Assert.Contains(ReturnPathEvidence.Build(domain), route => route.Name == "esp.test" && !route.IsSubdomain);
    }

    private static ReportRecordAuthDetail Detail(string name, string? scope) =>
        new() { Domain = name, Scope = scope, Mechanism = DmarcAuthMechanism.Spf, Result = DmarcMechanismResult.Pass };
    private static Report Report(ReportRecord record) => new()
    {
        RawXml = "", ReportingOrg = "receiver", ReportId = Guid.NewGuid().ToString(),
        ReceivedUtc = DateTimeOffset.UtcNow, DateRangeEndUtc = DateTimeOffset.UtcNow, Records = [record]
    };
}
