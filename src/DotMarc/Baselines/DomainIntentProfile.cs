using DotMarc.Data;

namespace DotMarc.Baselines;

public enum DomainIntentProfile { Active, Parked, Alias }

public sealed record EffectiveDomainIntentProfile(
    DomainIntentProfile? Profile, bool Conflict, string Source, bool ExpectRegularReports);

public static class DomainIntentProfileResolver
{
    public static EffectiveDomainIntentProfile Resolve(Domain domain)
    {
        if (domain.IntentProfile is { } own && !Enum.IsDefined(own))
            throw new InvalidOperationException($"Domain {domain.Id} has an invalid intent profile.");
        var groups = domain.Groups
            .Where(group => group.IntentProfile is not null)
            .ToList();
        if (groups.Any(group => !Enum.IsDefined(group.IntentProfile!.Value)))
            throw new InvalidOperationException($"A group assigned to domain {domain.Id} has an invalid intent profile.");
        var profiles = groups.Select(group => group.IntentProfile!.Value).Distinct().ToList();
        var hasCustomGroup = domain.Groups.Any(group => group.DomainBaselineId is not null && group.IntentProfile is null);
        var hasOwnBaseline = domain.DomainBaselineId is not null;
        var conflict = !hasOwnBaseline && domain.IntentProfile is null
            && (profiles.Count > 1 || (hasCustomGroup && profiles.Count > 0));
        var profile = domain.IntentProfile ?? (!hasOwnBaseline && !hasCustomGroup && profiles.Count == 1 ? profiles[0] : null);
        var source = domain.IntentProfile is not null ? "Domain"
            : hasOwnBaseline ? "Custom domain baseline"
            : conflict ? "Conflicting groups"
            : profile is not null ? "Group"
            : "Unassigned";
        var expectsReports = domain.IsMonitored && (domain.ExpectRegularReportsOverride
            ?? (profile is null ? true : profile == DomainIntentProfile.Active));
        return new(profile, conflict, source, expectsReports);
    }
}
