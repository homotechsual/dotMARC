using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.DnsPush;
using Xunit;

namespace DotMarc.Tests.DnsPush;

public sealed class MxChangeBuilderTests
{
    [Theory]
    [InlineData("0 .", null)]
    [InlineData("10 MAIL.Example.", null)]
    [InlineData("65536 mail.example", "priority")]
    [InlineData("-1 mail.example", "priority")]
    [InlineData("10 192.0.2.1", "hostname")]
    [InlineData("10 https://mail.example", "hostname")]
    [InlineData("10 .", "Null MX")]
    public void ValidatesMailServersAndNullMx(string value, string? error)
    {
        var result = MxRecord.Validate([value]);
        if (error is null) Assert.Null(result);
        else Assert.Contains(error, result);
    }

    [Fact]
    public void RefusesMixedNullMxAndDuplicates()
    {
        Assert.Contains("only", MxRecord.Validate(["0 .", "10 mail.example"]));
        Assert.Contains("duplicate", MxRecord.Validate(["10 mail.example", "10 MAIL.EXAMPLE."]));
        Assert.NotNull(MxRecord.Validate([]));
    }

    [Fact]
    public async Task ReplacesCompleteSetWithReviewedAdditionsAndRemovals()
    {
        var lookup = new Lookup(["10 old.example.", "20 backup.example."]);
        var plan = await BuildAsync(lookup, ["0 ."], lookup.Values);
        var change = Assert.Single(plan.Changes);
        Assert.Equal(DnsRecordChangeKind.ReplaceMxRecords, change.Kind);
        Assert.Equal(["0 ."], change.DesiredValues);
        Assert.Equal(lookup.Values, change.ValuesToRemove);
        var review = DnsPushReview.From(plan);
        Assert.Equal("0 .", Assert.Single(review.Additions).Content);
        Assert.Equal(2, review.Removals.Count);
    }

    [Fact]
    public async Task RemovingOnlyABackupMxStillRequiresReview()
    {
        var lookup = new Lookup(["10 mail.example.", "20 backup.example."]);
        var plan = await BuildAsync(lookup, ["10 mail.example."], lookup.Values);
        var review = DnsPushReview.From(plan);

        Assert.False(review.NothingToChange);
        Assert.Empty(review.Additions);
        Assert.Equal("20 backup.example.", Assert.Single(review.Removals).Content);
    }

    [Fact]
    public async Task RefusesChangedRecordsButIgnoresOrderCaseAndTrailingDots()
    {
        var lookup = new Lookup(["10 mail.example", "20 BACKUP.example."]);
        Assert.Equal("mx-changed", (await BuildAsync(lookup, ["0 ."], ["10 other.example"])).Refusal);
        Assert.Null((await BuildAsync(lookup, ["0 ."], ["20 backup.example", "10 MAIL.example."])).Refusal);
        Assert.Equal("nothing-to-push", (await BuildAsync(lookup, lookup.Values, lookup.Values)).Refusal);
    }

    [Fact]
    public async Task InvalidPayloadAndLookupFailuresNeverProducePlans()
    {
        var lookup = new Lookup([]);
        Assert.Equal("invalid", (await BuildAsync(lookup, ["10 ."], [])).Refusal);
        Assert.Equal("invalid", (await new MxChangeBuilder(lookup).BuildAsync(
            new(new Domain { Name = "contoso.example" }, "cloudflare", "contoso.example", """{"Proposed":null}"""), default)).Refusal);
        lookup.Fail = true;
        Assert.Equal("error", (await BuildAsync(lookup, ["0 ."], [])).Refusal);
    }

    [Fact]
    public async Task CnameDelegationIsNotTreatedAsAnEmptyMxSet()
    {
        await Assert.ThrowsAsync<FormatException>(() => MxRecord.LookupAsync(new DelegatedLookup(), "contoso.example", default));
    }

    private static Task<DnsChangePlan> BuildAsync(Lookup lookup, List<string> proposed, IEnumerable<string> startedFrom) =>
        new MxChangeBuilder(lookup).BuildAsync(new(new Domain { Name = "contoso.example" }, "cloudflare", "contoso.example",
            new MxPushPayload(proposed, MxRecord.Fingerprint(startedFrom)).Serialize()), default);

    private sealed class Lookup(List<string> values) : IObservedDnsRecordLookup
    {
        public List<string> Values { get; } = values;
        public bool Fail { get; set; }
        public Task<IReadOnlyList<ObservedDnsRecord>> GetRecordsAsync(string name, ObservedDnsRecordType type, CancellationToken cancellationToken) =>
            Fail ? throw new HttpRequestException("DNS unavailable")
                : Task.FromResult<IReadOnlyList<ObservedDnsRecord>>(Values.Select(value => new ObservedDnsRecord(name, type, value)).ToList());
    }
    private sealed class DelegatedLookup : IObservedDnsRecordLookup
    {
        public Task<IReadOnlyList<ObservedDnsRecord>> GetRecordsAsync(string name, ObservedDnsRecordType type, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ObservedDnsRecord>>([new(name, ObservedDnsRecordType.Cname, "other.example.")]);
    }
}
