namespace DotMarc.Baselines;

public sealed record BaselineValue(bool? Value, string Source, IReadOnlyList<string> Groups)
{
    public bool Conflict => Source == "Conflict";
}

public sealed record BaselineExpectations(
    BaselineValue SendingProhibited, BaselineValue ReceivingProhibited,
    BaselineValue RequireDmarcReporting, BaselineValue ExpectRegularReports);

/// <summary>Resolves a hypothetical choice; this preview does not apply or persist assignments.</summary>
public static class DomainBaselinePreview
{
    public static BaselineExpectations Resolve(DomainBaselineInput overrides, DomainBaseline? domainBaseline,
        IEnumerable<(string GroupName, DomainBaseline Baseline)> groupBaselines, DomainBaselineInput fallback)
    {
        var groups = groupBaselines.ToList();
        BaselineValue Field(Func<DomainBaselineInput, bool?> fromInput, Func<DomainBaseline, bool?> fromBaseline)
        {
            if (fromInput(overrides) is { } own) return new(own, "Domain override", []);
            if (domainBaseline is not null && fromBaseline(domainBaseline) is { } direct)
                return new(direct, "Domain baseline", []);
            var contributions = groups.Where(g => fromBaseline(g.Baseline) is not null)
                .OrderBy(g => g.GroupName, StringComparer.OrdinalIgnoreCase).ToList();
            var values = contributions.Select(g => fromBaseline(g.Baseline)!.Value).Distinct().ToList();
            var names = contributions.Select(g => g.GroupName).ToList();
            if (values.Count > 1) return new(null, "Conflict", names);
            if (values.Count == 1) return new(values[0], "Groups", names);
            return new(fromInput(fallback), "Existing", []);
        }
        return new(
            Field(x => x.SendingProhibited, x => x.SendingProhibited),
            Field(x => x.ReceivingProhibited, x => x.ReceivingProhibited),
            Field(x => x.RequireDmarcReporting, x => x.RequireDmarcReporting),
            Field(x => x.ExpectRegularReports, x => x.ExpectRegularReports));
    }
}
