using DotMarc.Data;

namespace DotMarc.Baselines;

public static class DkimSelectorResolver
{
    public static bool HasDomainOverride(Domain domain) =>
        domain.DkimSelectorsOverride || domain.DkimSelectors.Count > 0;

    public static IReadOnlyList<string> Resolve(Domain domain) =>
        HasDomainOverride(domain)
            ? domain.DkimSelectors
            : FromGroups(domain);

    public static IReadOnlyList<string> FromGroups(Domain domain) =>
        domain.Groups.OrderBy(group => group.Id).SelectMany(group => group.DkimSelectors)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
