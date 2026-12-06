using System.Text.Json;
using DotMarc.Data;
using DotMarc.Dns;

namespace DotMarc.Baselines;

public sealed record ResolvedDmarcOverrides(IReadOnlyDictionary<string, string?> Values, IReadOnlyList<string> Conflicts);

public static class DmarcRecordOverrides
{
    public static string? ParseInput(string? input)
    {
        var values = new SortedDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (input ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var removal = line.StartsWith('-');
            var separator = line.IndexOf('=');
            if (removal && separator >= 0 || !removal && separator <= 0)
                throw new ArgumentException("Enter each override as tag=value, or -tag to remove it.");
            var name = (removal ? line[1..] : line[..separator]).Trim().ToLowerInvariant();
            var value = removal ? null : line[(separator + 1)..].Trim();
            Validate(name, value);
            if (!values.TryAdd(name, value)) throw new ArgumentException($"The {name} tag is listed more than once.");
        }
        return values.Count == 0 ? null : JsonSerializer.Serialize(values);
    }

    public static string Format(string? json) => string.Join('\n', Read(json).Select(pair =>
        pair.Value is null ? $"-{pair.Key}" : $"{pair.Key}={pair.Value}"));

    public static ResolvedDmarcOverrides Resolve(Domain domain)
    {
        var own = Read(domain.DmarcRecordOverridesJson);
        var groups = domain.Groups.OrderBy(group => group.Id).Select(group => Read(group.DmarcRecordOverridesJson)).ToList();
        var result = new SortedDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new List<string>();
        foreach (var name in groups.SelectMany(group => group.Keys).Concat(own.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
        {
            if (own.TryGetValue(name, out var direct))
            {
                result[name] = direct;
                continue;
            }
            var values = groups.Where(group => group.ContainsKey(name)).Select(group => group[name]).Distinct(StringComparer.Ordinal).ToList();
            if (values.Count > 1) conflicts.Add(name);
            else result[name] = values[0];
        }
        return new(result, conflicts);
    }

    public static string Apply(string record, IReadOnlyDictionary<string, string?> values)
    {
        var tags = DmarcTagList.Parse(record);
        foreach (var (name, value) in values)
        {
            var index = tags.FindIndex(tag => tag.IsNamed(name));
            tags.RemoveAll(tag => tag.IsNamed(name));
            if (value is not null)
                tags.Insert(index < 0 ? tags.Count : Math.Min(index, tags.Count), new DmarcTag(name, value));
        }
        return string.Join("; ", tags.Select(tag => tag.Raw));
    }

    public static IReadOnlyDictionary<string, string?> Read(string? json)
    {
        if (json is null) return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var values = JsonSerializer.Deserialize<Dictionary<string, string?>>(json)
            ?? throw new JsonException("DMARC record overrides are invalid.");
        var normalized = new SortedDictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
        {
            Validate(key, value);
            if (!normalized.TryAdd(key.ToLowerInvariant(), value))
                throw new JsonException("DMARC record overrides contain duplicate tags.");
        }
        return normalized;
    }

    private static void Validate(string name, string? value)
    {
        if (name.Length is < 1 or > 32 || !char.IsAsciiLetter(name[0])
            || name.Any(character => !char.IsAsciiLetterOrDigit(character) && character != '_'))
            throw new ArgumentException("A DMARC tag name must start with a letter and contain only letters, digits or underscores.");
        if (name.Equals("v", StringComparison.OrdinalIgnoreCase) || name.Equals("p", StringComparison.OrdinalIgnoreCase)
            || name.Equals("sp", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Set p and sp using the policy target; v cannot be overridden.");
        if (value is null) return;
        if (value.Length is < 1 or > 2048 || value.Any(character => char.IsControl(character) || character == ';'))
            throw new ArgumentException($"The {name} value is empty, too long, or contains an invalid character.");
        if (name.Equals("np", StringComparison.OrdinalIgnoreCase) && DmarcTagList.ParseLevel(value) is null)
            throw new ArgumentException("np must be none, quarantine or reject.");
        if ((name.Equals("adkim", StringComparison.OrdinalIgnoreCase) || name.Equals("aspf", StringComparison.OrdinalIgnoreCase))
            && value is not ("r" or "s"))
            throw new ArgumentException($"{name} must be r or s.");
        if (name.Equals("t", StringComparison.OrdinalIgnoreCase) && value is not ("y" or "n"))
            throw new ArgumentException("t must be y or n.");
        if (name.Equals("pct", StringComparison.OrdinalIgnoreCase) && (!int.TryParse(value, out var percent) || percent is < 0 or > 100))
            throw new ArgumentException("pct must be between 0 and 100.");
        if ((name.Equals("rua", StringComparison.OrdinalIgnoreCase) || name.Equals("ruf", StringComparison.OrdinalIgnoreCase))
            && value.Split(',', StringSplitOptions.TrimEntries).Any(uri => !uri.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || !uri.Contains('@')))
            throw new ArgumentException($"{name} must contain comma-separated mailto: addresses.");
    }
}
