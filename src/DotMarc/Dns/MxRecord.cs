using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DotMarc.Data;

namespace DotMarc.Dns;

public sealed record MxRecord(int Preference, string Exchange)
{
    public string Format() => $"{Preference.ToString(CultureInfo.InvariantCulture)} {Exchange}";

    public static MxRecord Parse(string value)
    {
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var preference))
            throw new FormatException("An MX record needs a priority from 0 to 65535 and a mail server hostname.");
        if (parts[1] == ".") return new(preference, ".");
        if (!DomainNameValidator.TryNormalize(parts[1], out var exchange))
            throw new FormatException("An MX mail server must be a full hostname, not an IP address or URL.");
        return new(preference, exchange + ".");
    }

    public static string? Validate(IReadOnlyList<string> values)
    {
        if (values.Count == 0) return "Add at least one mail server, or choose that this domain receives no mail.";
        try
        {
            var records = values.Select(Parse).ToList();
            if (records.Any(record => record.Exchange == ".") && (records.Count != 1 || records[0].Preference != 0))
                return "Null MX must be the only MX record, with priority 0 and exchange '.'.";
            if (records.Distinct().Count() != records.Count) return "Remove duplicate MX records.";
            return null;
        }
        catch (FormatException exception)
        {
            return exception.Message;
        }
    }

    public static List<string> Normalize(IEnumerable<string> values) =>
        values.Select(Parse).OrderBy(record => record.Preference).ThenBy(record => record.Exchange, StringComparer.Ordinal)
            .Select(record => record.Format()).ToList();

    public static string Fingerprint(IEnumerable<string> values) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Normalize(values)))));

    public static async Task<List<string>> LookupAsync(IObservedDnsRecordLookup lookup, string name, CancellationToken cancellationToken)
    {
        var records = await lookup.GetRecordsAsync(name, ObservedDnsRecordType.Mx, cancellationToken).ConfigureAwait(false);
        if (records.Any(record => record.Type == ObservedDnsRecordType.Cname
            || !string.Equals(record.Name.TrimEnd('.'), name.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)))
            throw new FormatException("MX is delegated through a CNAME or returned records for another name. Edit it at your DNS provider.");
        return Normalize(records.Where(record => record.Type == ObservedDnsRecordType.Mx).Select(record => record.Value));
    }
}
