namespace DotMarc.Data;

/// <summary>The result of the most recent MX DNS check for a Domain - see
/// DotMarc.Dns.MxDnsChecker. An explicit RFC 7505 null MX ("0 .") is NullMx - an intentional "this
/// domain does not receive mail" DNS policy, independent of sending intent. NotChecked is listed
/// first so it is the enum's (and the database column's) default value.</summary>
public enum MxCheckStatus
{
    NotChecked,
    Ok,
    NullMx,
    MissingRecord,
    UnresolvableTarget,
    Misconfigured
}
