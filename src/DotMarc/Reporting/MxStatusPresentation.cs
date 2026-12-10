using DotMarc.Data;
using MudBlazor;

namespace DotMarc.Reporting;

/// <summary>Maps MxCheckStatus to the MudBlazor color/label pair used on DomainDetail.razor's
/// Overview health checklist - same shared-presentation-logic precedent as
/// DmarcStatusPresentation.</summary>
public static class MxStatusPresentation
{
    public static Color GetColor(MxCheckStatus status) => status switch
    {
        MxCheckStatus.Ok or MxCheckStatus.NullMx => Color.Success,
        MxCheckStatus.UnresolvableTarget => Color.Warning,
        MxCheckStatus.MissingRecord or MxCheckStatus.Misconfigured => Color.Error,
        _ => Color.Default
    };

    public static string GetLabel(MxCheckStatus status) => status switch
    {
        MxCheckStatus.Ok => "OK",
        MxCheckStatus.NullMx => "Null MX (no inbound mail)",
        MxCheckStatus.MissingRecord => "No MX record",
        MxCheckStatus.UnresolvableTarget => "Target does not resolve",
        MxCheckStatus.Misconfigured => "Misconfigured",
        _ => "Not checked yet"
    };
}
