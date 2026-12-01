using System.Text;

namespace DotMarc.DnsPush;

/// <summary>Shared answer-chain parsing for DmarcTxtLookup/TlsrptTxtLookup: both query type=TXT
/// against a name that might actually be a CNAME to somewhere else (e.g. a domain's _dmarc record
/// delegated to a third-party DMARC monitoring service). A plain TXT query transparently follows
/// CNAMEs, so the raw DNS-over-HTTPS answer array is the only place that hop is still visible - /// type 5 is CNAME, type 16 is TXT, per standard DNS RR type numbers.</summary>
public static class DnsRecordLookupParsing
{
    public static DnsRecordLookupResult ParseTxtWithCnameDetection(IEnumerable<(int Type, string Data)>? answers)
    {
        if (answers is null)
        {
            return new DnsRecordLookupResult(null, null);
        }

        var list = answers.ToList();
        var cname = list.FirstOrDefault(a => a.Type == 5).Data;
        var txtValues = list.Where(a => a.Type == 16 && a.Data is not null).Select(a => DecodeTxtValue(a.Data)).ToList();
        return new DnsRecordLookupResult(txtValues.FirstOrDefault(), cname) { TxtValues = txtValues };
    }

    public static string DecodeTxtValue(string data)
    {
        if (!data.StartsWith('"')) return data;

        var value = new StringBuilder();
        var index = 0;
        while (index < data.Length)
        {
            if (data[index++] != '"') throw new FormatException("Expected a quoted DNS TXT segment.");
            var closed = false;
            while (index < data.Length)
            {
                var character = data[index++];
                if (character == '"')
                {
                    closed = true;
                    break;
                }
                if (character == '\\')
                {
                    if (index == data.Length) throw new FormatException("Incomplete DNS TXT escape.");
                    character = data[index++];
                    if (char.IsAsciiDigit(character))
                    {
                        if (index + 1 >= data.Length || !char.IsAsciiDigit(data[index]) || !char.IsAsciiDigit(data[index + 1]))
                            throw new FormatException("Expected three digits in a DNS TXT escape.");
                        var octet = (character - '0') * 100 + (data[index++] - '0') * 10 + data[index++] - '0';
                        if (octet > byte.MaxValue) throw new FormatException("DNS TXT escape exceeds one octet.");
                        character = (char)octet;
                    }
                }
                value.Append(character);
            }
            if (!closed) throw new FormatException("Unterminated DNS TXT segment.");
            if (index < data.Length && !char.IsWhiteSpace(data[index]))
                throw new FormatException("Expected whitespace between DNS TXT segments.");
            while (index < data.Length && char.IsWhiteSpace(data[index])) index++;
        }
        return value.ToString();
    }
}
