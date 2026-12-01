using DotMarc.Data;

namespace DotMarc.Reporting;

public sealed record ReturnPathRoute(string Name, long Messages, long RawSpfPass, long AlignedSpfPass,
    long AlignedDkimPass, long DmarcFailed, DateTimeOffset LastSeenUtc, bool IsSubdomain);

public sealed record ReturnPathObservation(int RowId, string Name, DmarcMechanismResult Result,
    AuthResult AlignedSpf, AuthResult AlignedDkim, int Messages, DateTimeOffset LastSeenUtc);

public static class ReturnPathEvidence
{
    public const int MaxCheckedSubdomains = 50;

    public static IReadOnlyList<ReturnPathRoute> Build(Domain domain) =>
        Build(domain.Name, domain.Reports.SelectMany(report => report.Records.Select(record => new { Record = record, report.DateRangeEndUtc }))
            .SelectMany((item, index) => item.Record.AuthDetails
                .Where(detail => detail.Mechanism == DmarcAuthMechanism.Spf
                    && string.Equals(detail.Scope, "mfrom", StringComparison.OrdinalIgnoreCase))
                .Select(detail => new ReturnPathObservation(index, detail.Domain, detail.Result, item.Record.SpfResult,
                    item.Record.DkimResult, item.Record.MessageCount, item.DateRangeEndUtc))));

    public static IReadOnlyList<ReturnPathRoute> Build(string domainName, IEnumerable<ReturnPathObservation> observations)
    {
        return observations.Select(item => new { Observation = item,
                Name = DomainNameValidator.TryNormalize(item.Name.TrimEnd('.'), out var name) ? name : null })
            .Where(item => item.Name is not null)
            .GroupBy(item => item.Name!, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var records = group.GroupBy(item => item.Observation.RowId).Select(row => row.Select(item => item.Observation).ToList()).ToList();
                return new ReturnPathRoute(group.Key,
                    records.Sum(row => (long)row[0].Messages),
                    records.Where(row => row.Any(item => item.Result == DmarcMechanismResult.Pass)).Sum(row => (long)row[0].Messages),
                    records.Where(row => row[0].AlignedSpf == AuthResult.Pass).Sum(row => (long)row[0].Messages),
                    records.Where(row => row[0].AlignedDkim == AuthResult.Pass).Sum(row => (long)row[0].Messages),
                    records.Where(row => row[0].AlignedSpf != AuthResult.Pass && row[0].AlignedDkim != AuthResult.Pass).Sum(row => (long)row[0].Messages),
                    group.Max(item => item.Observation.LastSeenUtc),
                    group.Key.EndsWith("." + domainName, StringComparison.OrdinalIgnoreCase));
            })
            .OrderByDescending(route => route.LastSeenUtc).ThenBy(route => route.Name, StringComparer.Ordinal)
            .ToList();
    }

    public static IEnumerable<ReturnPathRoute> Checkable(Domain domain) =>
        Build(domain).Where(route => route.IsSubdomain).Take(MaxCheckedSubdomains);
}
