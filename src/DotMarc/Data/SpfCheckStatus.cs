namespace DotMarc.Data;

/// <summary>The result of the most recent SPF DNS check for a Domain - see
/// DotMarc.Dns.SpfDnsChecker. NullSpf means v=spf1 -all at the checked DNS name, not a prohibition
/// on sending as the visible From domain through other Return-Paths or aligned DKIM. NotChecked is listed first
/// so it is the enum's (and the database column's) default value.</summary>
public enum SpfCheckStatus
{
    NotChecked,
    Ok,
    NullSpf,
    MissingRecord,
    MultipleRecords,
    Misconfigured,
    TooManyLookups
}
