using System.Text.RegularExpressions;
using DotMarc.Data;
using DotMarc.DnsPush;

namespace DotMarc.Dns;

/// <summary>Tidies and checks a DKIM record pasted from a mail platform's admin console, which often wraps a long key
/// in quoted 255-character chunks or breaks it across lines.</summary>
public static partial class DkimRecordValue
{
    public static string Normalize(DkimRecordType type, string pasted)
    {
        var text = pasted.Trim();
        var chunks = QuotedChunk().Matches(text);
        if (chunks.Count > 0)
        {
            text = string.Concat(chunks.Select(chunk => chunk.Groups[1].Value.Replace("\\\"", "\"")));
        }

        if (type == DkimRecordType.Cname)
        {
            return Whitespace().Replace(text, "").TrimEnd('.').ToLowerInvariant();
        }

        // Line breaks inside the key are artefacts of the console's display; spaces between tags are collapsed.
        text = text.Replace("\r", "").Replace("\n", "");
        text = Whitespace().Replace(text, " ").Trim();
        return PublicKeyTag().Replace(text, match => match.Groups[1].Value + match.Groups[2].Value + Whitespace().Replace(match.Groups[3].Value, ""));
    }

    /// <summary>Why a value can't be used, or null if it can.</summary>
    public static string? Validate(DkimRecordType type, string value) => type switch
    {
        // An unfinished Microsoft 365 template: the tenant part after ._domainkey is still to be filled in.
        DkimRecordType.Cname when value.EndsWith("_domainkey", StringComparison.OrdinalIgnoreCase) =>
            "The target stops at _domainkey. Finish it with the rest your mail platform gives you.",
        DkimRecordType.Cname when !HostName().IsMatch(value) => "That isn't a host name. Paste the CNAME target the mail platform gives you.",
        DkimRecordType.Txt when !TryReadTags(value, out var tags) || !tags.TryGetValue("p", out var key) || key.Length == 0 =>
            "A DKIM TXT value needs an unambiguous set of tags and a p= tag with the public key.",
        _ => null
    };

    public static bool MatchesTxt(string actual, string expected) =>
        TryReadTags(actual, out var actualTags)
        && TryReadTags(expected, out var expectedTags)
        && actualTags.Count == expectedTags.Count
        && actualTags.All(tag => expectedTags.TryGetValue(tag.Key, out var value) && tag.Value == value);

    private static bool TryReadTags(string value, out Dictionary<string, string> tags)
    {
        tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? firstTag = null;
        foreach (var part in Normalize(DkimRecordType.Txt, value).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0) return false;
            var name = part[..separator].Trim();
            var tagValue = part[(separator + 1)..].Trim();
            if (!TagName().IsMatch(name) || !tags.TryAdd(name,
                    string.Equals(name, "p", StringComparison.OrdinalIgnoreCase) ? Whitespace().Replace(tagValue, "") : tagValue))
                return false;
            firstTag ??= name;
        }
        return tags.Count > 0 && (!tags.TryGetValue("v", out var version)
            || version == "DKIM1" && string.Equals(firstTag, "v", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The p= tag's key with any whitespace removed, or null if there isn't one.</summary>
    public static string? PublicKey(string txt) =>
        txt.Split(';', StringSplitOptions.TrimEntries)
            .Where(tag => tag.IndexOf('=') is var separator and > 0 && string.Equals(tag[..separator].Trim(), "p", StringComparison.OrdinalIgnoreCase))
            .Select(tag => Whitespace().Replace(tag[(tag.IndexOf('=') + 1)..], ""))
            .FirstOrDefault();

    /// <summary>RFC 6376 revocation is an explicitly empty p tag, not an absent or malformed tag.</summary>
    public static bool IsRevoked(string txt)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? firstTag = null;
        foreach (var part in txt.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0 || !TagName().IsMatch(part[..separator].Trim())
                || !tags.TryAdd(part[..separator].Trim(), part[(separator + 1)..].Trim()))
                return false;
            firstTag ??= part[..separator].Trim();
        }
        return tags.TryGetValue("p", out var key) && key.Length == 0
            && (!tags.TryGetValue("v", out var version) || version == "DKIM1" && string.Equals(firstTag, "v", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Fastmail's DKIM records are CNAMEs whose targets follow from the selector and domain.</summary>
    public static string? FastmailTarget(string selector, string domainName) =>
        selector is "fm1" or "fm2" or "fm3" ? $"{selector}.{domainName}.dkim.fmhosted.com" : null;

    /// <summary>A selector's record as it's published now, ready to store: the CNAME target if it's delegated, otherwise
    /// a TXT value that carries a key. Null when nothing usable is published.</summary>
    public static (DkimRecordType Type, string Value)? FromPublished(DnsRecordLookupResult published)
    {
        if (!string.IsNullOrWhiteSpace(published.DelegatedToCname))
        {
            return (DkimRecordType.Cname, Normalize(DkimRecordType.Cname, published.DelegatedToCname));
        }

        if (published.DirectValue is { } direct && !string.IsNullOrEmpty(PublicKey(Normalize(DkimRecordType.Txt, direct))))
        {
            return (DkimRecordType.Txt, Normalize(DkimRecordType.Txt, direct));
        }

        return null;
    }

    /// <summary>The part of a Microsoft 365 selector's CNAME target that follows from the selector and domain. The rest,
    /// the tenant's onmicrosoft.com prefix and (for domains added since May 2025) a partition letter Microsoft assigns, can't
    /// be known, so only this much is filled in.</summary>
    public static string? Microsoft365TargetStart(string selector, string domainName) =>
        selector is "selector1" or "selector2" ? $"{selector}-{domainName.ToLowerInvariant().Replace('.', '-')}._domainkey." : null;

    /// <summary>The selector1 and selector2 targets found in text pasted from Microsoft 365: Get-DkimSigningConfig's
    /// Selector1CNAME and Selector2CNAME, or the Defender portal's Publish CNAMEs section. Either target format is read.</summary>
    public static IReadOnlyDictionary<string, string> Microsoft365Targets(string pasted)
    {
        var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Microsoft365Target().Matches(pasted))
        {
            targets.TryAdd($"selector{match.Groups[1].Value}", Normalize(DkimRecordType.Cname, match.Value));
        }

        return targets;
    }

    /// <summary>How a stored record reads in the audit log, such as "CNAME target.example".</summary>
    public static string Describe(DomainDkimRecord record) => $"{record.RecordType.ToString().ToUpperInvariant()} {record.Value}";

    [GeneratedRegex("\"((?:[^\"\\\\]|\\\\.)*)\"")]
    private static partial Regex QuotedChunk();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*$")]
    private static partial Regex TagName();

    [GeneratedRegex(@"\bselector([12])-[a-z0-9-]+\._domainkey\.[a-z0-9-]+(?:\.[a-z0-9-]+)+\.?", RegexOptions.IgnoreCase)]
    private static partial Regex Microsoft365Target();

    [GeneratedRegex(@"(^|;)(\s*p\s*=)([^;]*)", RegexOptions.IgnoreCase)]
    private static partial Regex PublicKeyTag();

    // Labels of letters, digits, hyphens and underscores (DKIM targets contain _domainkey), at least two of them.
    [GeneratedRegex(@"^(?=.{1,253}$)[a-z0-9_-]{1,63}(\.[a-z0-9_-]{1,63})+$", RegexOptions.IgnoreCase)]
    private static partial Regex HostName();
}
