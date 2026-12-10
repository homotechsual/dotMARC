namespace DotMarc.DnsPush;

public sealed record DkimProviderRecord(string Selector, string Type);

public sealed record DkimProviderDiscoveryResult(
    IReadOnlyList<DkimProviderRecord> Records, bool Complete, string? Error);

public interface IDkimProviderDiscovery
{
    Task<string> BuildDkimDiscoveryAuthorizationUrlAsync(
        string state, string codeChallenge, string redirectUri, CancellationToken cancellationToken);

    Task<DkimProviderDiscoveryResult> DiscoverDkimAsync(
        IDnsPushSession session, string zoneName, string domainName, CancellationToken cancellationToken);
}

public static class DkimProviderDiscovery
{
    public static bool ZoneContainsDomain(string zoneName, string domainName)
    {
        var zone = zoneName.TrimEnd('.');
        var domain = domainName.TrimEnd('.');
        return zone.Length > 0 && (string.Equals(zone, domain, StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase));
    }

    public static DkimProviderRecord? Match(string domainName, string name, string type)
    {
        if (!string.Equals(type, "TXT", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(type, "CNAME", StringComparison.OrdinalIgnoreCase))
            return null;

        var domain = domainName.TrimEnd('.').ToLowerInvariant();
        var owner = name.TrimEnd('.').ToLowerInvariant();
        var suffix = $"._domainkey.{domain}";
        if (!owner.EndsWith(suffix, StringComparison.Ordinal) || owner.Length > 253)
            return null;
        var selector = owner[..^suffix.Length];
        var labels = selector.Split('.');
        if (labels.Length == 0 || labels.Any(label =>
            label != "*" && (label.Length is 0 or > 63
                || !char.IsAsciiLetterOrDigit(label[0]) || !char.IsAsciiLetterOrDigit(label[^1])
                || label.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '-'))))
            return null;
        if (labels.Skip(1).Contains("*"))
            return null;
        return new DkimProviderRecord(selector, type.ToUpperInvariant());
    }
}
