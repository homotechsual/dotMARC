using DotMarc.Notifications;
using Xunit;

namespace DotMarc.Tests.Notifications;

public sealed class AlertRuleSetTests
{
    private static DomainFacts Facts(int domainId = 1, int[]? groups = null, int[]? tags = null) =>
        new(domainId, (groups ?? []).ToHashSet(), (tags ?? []).ToHashSet());

    private static AlertRule Rule(int id, int position, string kind = AlertTypes.MissedReport, bool enabled = true, bool stop = true, params AlertRuleScopeEntry[] scope) => new()
    {
        Id = id, Kind = kind, Name = $"Rule {id}", Severity = "Warning", Position = position, Enabled = enabled, StopProcessing = stop, Scope = [.. scope]
    };

    private static AlertRuleScopeEntry Include(AlertRuleScopeTarget target, int targetId) => new() { Target = target, TargetId = targetId };
    private static AlertRuleScopeEntry Exclude(AlertRuleScopeTarget target, int targetId) => new() { Target = target, TargetId = targetId, Exclude = true };

    private static IReadOnlyList<int> Ids(IReadOnlyList<ResolvedAlertRule> resolved) => resolved.Select(rule => rule.RuleId).ToList();

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public void MinimumDomainAgeMatchesAtTheExactElapsedBoundary(int secondsAfterBoundary, bool matches)
    {
        var firstSeen = new DateTimeOffset(2026, 12, 1, 12, 30, 0, TimeSpan.Zero);
        var rule = Rule(1, 10);
        rule.MinimumDomainAgeDays = 3;
        var facts = new DomainFacts(1, new HashSet<int>(), new HashSet<int>(), firstSeen, firstSeen.AddDays(3).AddSeconds(secondsAfterBoundary));
        Assert.Equal(matches, new AlertRuleSet([rule]).For(AlertTypes.MissedReport, facts).Count == 1);
        Assert.Equal(matches ? 1 : 0, AlertRulePresentation.Reach([rule], [facts])[0].AppliesTo);
    }

    [Fact]
    public void AgeConditionDoesNotBlockLaterRulesAndUnknownAgeNeverMatches()
    {
        var ageRule = Rule(1, 10);
        ageRule.MinimumDomainAgeDays = 7;
        var fallback = Rule(2, 20);
        var rules = new AlertRuleSet([ageRule, fallback]);
        Assert.Equal([2], Ids(rules.For(AlertTypes.MissedReport, Facts())));
        Assert.Equal([2], Ids(rules.For(AlertTypes.MissedReport,
            new DomainFacts(1, new HashSet<int>(), new HashSet<int>(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow))));
        Assert.Equal([2], Ids(rules.For(AlertTypes.MissedReport,
            new DomainFacts(1, new HashSet<int>(), new HashSet<int>(), DateTimeOffset.UtcNow.AddDays(-10)))));
    }

    [Fact]
    public void For_ReturnsTheDefaultRule_ForAnyDomain()
    {
        var rules = AlertRuleSet.Defaults();

        var resolved = rules.For(AlertTypes.MissedReport, Facts(domainId: 77, groups: [4], tags: [9]));

        var only = Assert.Single(resolved);
        Assert.Equal(AlertTypes.MissedReport, only.Rule.Kind);
    }

    [Fact]
    public void For_SkipsADisabledRule()
    {
        var rules = new AlertRuleSet([Rule(1, 10, enabled: false), Rule(2, 20)]);

        Assert.Equal([2], Ids(rules.For(AlertTypes.MissedReport, Facts())));
    }

    [Theory]
    [InlineData(AlertRuleScopeTarget.Group, 4, true)]
    [InlineData(AlertRuleScopeTarget.Group, 5, false)]
    [InlineData(AlertRuleScopeTarget.Tag, 9, true)]
    [InlineData(AlertRuleScopeTarget.Tag, 8, false)]
    [InlineData(AlertRuleScopeTarget.Domain, 1, true)]
    [InlineData(AlertRuleScopeTarget.Domain, 2, false)]
    public void For_Include_MatchesByGroupTagOrDomain(AlertRuleScopeTarget target, int targetId, bool matches)
    {
        var rules = new AlertRuleSet([Rule(1, 10, scope: Include(target, targetId))]);

        var resolved = rules.For(AlertTypes.MissedReport, Facts(domainId: 1, groups: [4], tags: [9]));

        Assert.Equal(matches, resolved.Count == 1);
    }

    [Fact]
    public void For_AnyOneIncludeEntry_IsEnough()
    {
        var rules = new AlertRuleSet([Rule(1, 10, scope: [Include(AlertRuleScopeTarget.Group, 99), Include(AlertRuleScopeTarget.Tag, 9)])]);

        Assert.Single(rules.For(AlertTypes.MissedReport, Facts(tags: [9])));
    }

    [Fact]
    public void For_Exclude_RemovesADomainFromAnAllDomainsRule()
    {
        var rules = new AlertRuleSet([Rule(1, 10, scope: Exclude(AlertRuleScopeTarget.Domain, 1))]);

        Assert.Empty(rules.For(AlertTypes.MissedReport, Facts(domainId: 1)));
        Assert.Single(rules.For(AlertTypes.MissedReport, Facts(domainId: 2)));
    }

    [Fact]
    public void For_Exclude_OverridesAnInclude()
    {
        var rules = new AlertRuleSet([Rule(1, 10, scope: [Include(AlertRuleScopeTarget.Group, 4), Exclude(AlertRuleScopeTarget.Domain, 1)])]);

        Assert.Empty(rules.For(AlertTypes.MissedReport, Facts(domainId: 1, groups: [4])));
        Assert.Single(rules.For(AlertTypes.MissedReport, Facts(domainId: 2, groups: [4])));
    }

    [Fact]
    public void For_StopsAfterARuleThatStops()
    {
        var rules = new AlertRuleSet([Rule(1, 10), Rule(2, 20), Rule(3, 30)]);

        Assert.Equal([1], Ids(rules.For(AlertTypes.MissedReport, Facts())));
    }

    [Fact]
    public void For_ContinuesPastARuleThatDoesNotStop()
    {
        var rules = new AlertRuleSet([Rule(1, 10, stop: false), Rule(2, 20), Rule(3, 30)]);

        Assert.Equal([1, 2], Ids(rules.For(AlertTypes.MissedReport, Facts())));
    }

    [Fact]
    public void For_ADisabledRuleNeverStopsProcessing()
    {
        var rules = new AlertRuleSet([Rule(1, 10, enabled: false), Rule(2, 20)]);

        Assert.Equal([2], Ids(rules.For(AlertTypes.MissedReport, Facts())));
    }

    [Fact]
    public void For_OrdersByPosition_ThenId()
    {
        var rules = new AlertRuleSet([Rule(3, 20, stop: false), Rule(2, 20, stop: false), Rule(1, 30)]);

        Assert.Equal([2, 3, 1], Ids(rules.For(AlertTypes.MissedReport, Facts())));
    }

    [Fact]
    public void For_OnlyReturnsRulesOfTheKind()
    {
        var rules = new AlertRuleSet([Rule(1, 10, AlertTypes.MissedReport), Rule(2, 10, AlertTypes.TlsrptFailure)]);

        Assert.Equal([2], Ids(rules.For(AlertTypes.TlsrptFailure, Facts())));
    }

    [Fact]
    public void For_ASystemKind_IgnoresScope_AndNullFacts()
    {
        var rules = new AlertRuleSet([Rule(1, 10, AlertTypes.ApiKeyExpiring, scope: Include(AlertRuleScopeTarget.Group, 4))]);

        Assert.Single(rules.For(AlertTypes.ApiKeyExpiring, null));
    }

    [Fact]
    public void For_ReturnsNothing_WhenEveryRuleIsOutOfScope()
    {
        var rules = new AlertRuleSet([Rule(1, 10, scope: Include(AlertRuleScopeTarget.Group, 4))]);

        Assert.Empty(rules.For(AlertTypes.MissedReport, Facts(groups: [5])));
    }

    [Fact]
    public void For_ADomainKind_WithNoFacts_MatchesOnlyAnAllDomainsRule()
    {
        var rules = new AlertRuleSet([Rule(1, 10, scope: Include(AlertRuleScopeTarget.Group, 4)), Rule(2, 20)]);

        Assert.Equal([2], Ids(rules.For(AlertTypes.MissedReport, null)));
    }

    [Fact]
    public void Parameters_AreReadFromTheRule()
    {
        var rule = Rule(1, 10);
        rule.ParametersJson = "{\"days\":\"5\"}";
        var rules = new AlertRuleSet([rule]);

        var resolved = Assert.Single(rules.For(AlertTypes.MissedReport, Facts()));

        Assert.Equal(5, resolved.Parameters.Int(AlertRuleParameterKeys.MissingDays, fallback: 2));
    }

    [Fact]
    public void Any_IsTrueOnlyWhileAnEnabledRuleOfTheKindIsOn()
    {
        var rules = new AlertRuleSet([Rule(1, 10, AlertTypes.NewUnreviewedSender, enabled: false), Rule(2, 10, AlertTypes.TlsrptFailure)]);

        Assert.False(rules.Any(AlertTypes.NewUnreviewedSender));
        Assert.True(rules.Any(AlertTypes.TlsrptFailure));
        Assert.False(rules.Any(AlertTypes.MissedReport));
    }

    [Fact]
    public void Find_ReturnsARuleById()
    {
        var rules = new AlertRuleSet([Rule(1, 10), Rule(2, 20)]);

        Assert.Equal(2, rules.Find(2)!.Id);
        Assert.Null(rules.Find(99));
    }
}
