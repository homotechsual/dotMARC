using DotMarc.DnsPush;
using Xunit;

namespace DotMarc.Tests.DnsPush;

public sealed class DkimProviderDiscoveryTests
{
    [Theory]
    [InlineData("s._domainkey.example.com.", "TXT", "s", "TXT")]
    [InlineData("S.2026._domainkey.Example.COM", "cname", "s.2026", "CNAME")]
    [InlineData("*._domainkey.example.com", "TXT", "*", "TXT")]
    [InlineData("*.s._domainkey.example.com", "TXT", "*.s", "TXT")]
    public void MatchesSelectorsAndSeparatelyIdentifiesWildcards(string name, string type, string selector, string recordType)
    {
        Assert.Equal(new DkimProviderRecord(selector, recordType), DkimProviderDiscovery.Match("example.com", name, type));
    }

    [Theory]
    [InlineData("s._domainkey.other.example.com", "TXT")]
    [InlineData("s._domainkey.example.com.evil", "TXT")]
    [InlineData("_domainkey.example.com", "TXT")]
    [InlineData("s._domainkey.example.com", "MX")]
    [InlineData("bad/name._domainkey.example.com", "TXT")]
    [InlineData("s.*._domainkey.example.com", "TXT")]
    public void RejectsOtherDomainsTypesAndInvalidOwners(string name, string type) =>
        Assert.Null(DkimProviderDiscovery.Match("example.com", name, type));
}
