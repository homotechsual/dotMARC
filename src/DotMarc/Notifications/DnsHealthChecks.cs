using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.Baselines;

namespace DotMarc.Notifications;

public enum DnsCheckHealth
{
    Passing,
    Failing,

    /// <summary>Not checked yet, not applicable or not set up: never alerts.</summary>
    Ignored
}

/// <summary>One of the seven DNS health checks, as the alerts see it: which status passes or fails, when it last
/// ran.</summary>
public sealed record DnsHealthCheck(
    string Item,
    string AlertType,
    string Label,
    Func<Domain, DnsCheckHealth> Health,
    Func<Domain, DateTimeOffset?> CheckedUtc,
    Func<Domain, string> Status,
    Func<Domain, string?> Detail);

public static class DnsHealthChecks
{
    public static IReadOnlyList<DnsHealthCheck> All { get; } =
    [
        new(DnsHealthItems.Dmarc, AlertTypes.DmarcRecordBroken, "DMARC record",
            domain => domain.DmarcCheckStatus switch
            {
                // Another rua address beside dotMARC's own (within the limit) is information, not a fault.
                DmarcCheckStatus.Ok or DmarcCheckStatus.OtherReportAddresses => DnsCheckHealth.Passing,
                DmarcCheckStatus.NotChecked => DnsCheckHealth.Ignored,
                _ => DnsCheckHealth.Failing
            },
            domain => domain.DmarcCheckedUtc, domain => domain.DmarcCheckStatus.ToString(), domain => domain.DmarcCheckDetail),
        new(DnsHealthItems.DmarcAuthorization, AlertTypes.DmarcAuthorizationBroken, "DMARC authorization record",
            domain => domain.DmarcAuthorizationCheckStatus switch
            {
                DmarcAuthorizationCheckStatus.Ok => DnsCheckHealth.Passing,
                DmarcAuthorizationCheckStatus.Missing => DnsCheckHealth.Failing,
                _ => DnsCheckHealth.Ignored
            },
            domain => domain.DmarcAuthorizationCheckedUtc, domain => domain.DmarcAuthorizationCheckStatus.ToString(), domain => domain.DmarcAuthorizationCheckDetail),
        new(DnsHealthItems.Tlsrpt, AlertTypes.TlsrptRecordBroken, "TLS-RPT record",
            domain => domain.TlsrptCheckStatus switch
            {
                TlsrptCheckStatus.Ok => DnsCheckHealth.Passing,
                TlsrptCheckStatus.NotChecked => DnsCheckHealth.Ignored,
                _ => DnsCheckHealth.Failing
            },
            domain => domain.TlsrptCheckedUtc, domain => domain.TlsrptCheckStatus.ToString(), domain => domain.TlsrptCheckDetail),
        new(DnsHealthItems.Spf, AlertTypes.SpfRecordBroken, "SPF record",
            domain => DomainBaselineResolver.OperationalSending(domain) && BaselineDrift.NullSpf(domain.SpfCheckStatus) == BaselineDriftState.Differs
                ? DnsCheckHealth.Failing : domain.SpfCheckStatus switch
            {
                // A null SPF record (-all only) is the healthy state for a domain that sends no mail.
                SpfCheckStatus.Ok or SpfCheckStatus.NullSpf => DnsCheckHealth.Passing,
                SpfCheckStatus.NotChecked => DnsCheckHealth.Ignored,
                _ => DnsCheckHealth.Failing
            },
            domain => domain.SpfCheckedUtc, domain => domain.SpfCheckStatus.ToString(),
            domain => DomainBaselineResolver.OperationalSending(domain) && BaselineDrift.NullSpf(domain.SpfCheckStatus) == BaselineDriftState.Differs
                ? "No-sending intent conflicts with SPF authorizations. Review intent and publish null SPF if appropriate." : domain.SpfCheckDetail),
        new(DnsHealthItems.Mx, AlertTypes.MxRecordBroken, "MX",
            domain => DomainBaselineResolver.OperationalReceiving(domain) && BaselineDrift.NullMx(domain.MxCheckStatus) == BaselineDriftState.Differs
                ? DnsCheckHealth.Failing : domain.MxCheckStatus switch
            {
                MxCheckStatus.Ok or MxCheckStatus.NullMx => DnsCheckHealth.Passing,
                MxCheckStatus.NotChecked => DnsCheckHealth.Ignored,
                _ => DnsCheckHealth.Failing
            },
            domain => domain.MxCheckedUtc, domain => domain.MxCheckStatus.ToString(),
            domain => DomainBaselineResolver.OperationalReceiving(domain) && BaselineDrift.NullMx(domain.MxCheckStatus) == BaselineDriftState.Differs
                ? "No-receiving intent conflicts with receiving MX records. Review intent and use sole null MX (0 .) if appropriate." : domain.MxCheckDetail),
        new(DnsHealthItems.Dkim, AlertTypes.DkimRecordBroken, "DKIM",
            domain => DomainBaselineResolver.OperationalSending(domain) && domain.DkimCheckStatus == DkimCheckStatus.Missing
                ? DnsCheckHealth.Ignored : domain.DkimCheckStatus switch
            {
                DkimCheckStatus.Ok => DnsCheckHealth.Passing,
                DkimCheckStatus.NoSendingKeys => DomainBaselineResolver.OperationalSending(domain) ? DnsCheckHealth.Passing : DnsCheckHealth.Ignored,
                DkimCheckStatus.NotConfigured => DnsCheckHealth.Ignored,
                _ => DnsCheckHealth.Failing
            },
            domain => domain.DkimCheckedUtc, domain => domain.DkimCheckStatus.ToString(), domain => domain.DkimCheckDetail),
        new(DnsHealthItems.MtaSts, AlertTypes.MtaStsFailing, "MTA-STS",
            domain => !domain.MtaStsEnabled
                ? DnsCheckHealth.Ignored
                : domain.MtaStsStatus switch
                {
                    MtaStsStatus.Active => DnsCheckHealth.Passing,
                    MtaStsStatus.Failed => DnsCheckHealth.Failing,
                    // Still being set up: not a failure yet.
                    _ => DnsCheckHealth.Ignored
                },
            domain => domain.MtaStsCheckedUtc, domain => domain.MtaStsStatus.ToString(), domain => domain.MtaStsCheckDetail),
    ];

    public static DnsHealthCheck For(string item) => All.Single(check => check.Item == item);
}
