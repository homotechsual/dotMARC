using DotMarc.Data;

namespace DotMarc.Baselines;

public static class DomainBaselineResolver
{
    public static bool OperationalSending(Domain domain) =>
        Resolve(domain).SendingProhibited.Value ?? domain.SendingProhibited;

    public static bool OperationalReceiving(Domain domain) =>
        Resolve(domain).ReceivingProhibited.Value ?? domain.ReceivingProhibited;

    public static bool OperationalReportingDestination(Domain domain) =>
        Resolve(domain).RequireDmarcReporting.Value ?? domain.RequireDmarcReporting;

    public static bool OperationalExpectRegularReports(Domain domain) =>
        domain.IsMonitored && (Resolve(domain).ExpectRegularReports.Value
            ?? DomainIntentProfileResolver.Resolve(domain).ExpectRegularReports);

    /// <summary>Requires the domain baseline and group baselines to be loaded. A conflict has no effective value.</summary>
    public static BaselineExpectations Resolve(Domain domain)
    {
        var legacyProfile = DomainIntentProfileResolver.Resolve(domain);
        var fallbackReports = domain.ExpectRegularReportsOverride
            ?? (legacyProfile.Profile is null || legacyProfile.Profile == DomainIntentProfile.Active);
        var overrides = new DomainBaselineInput("", domain.SendingProhibitedOverride,
            domain.ReceivingProhibitedOverride, domain.RequireDmarcReportingOverride,
            domain.ExpectRegularReportsOverride, null, null);
        var fallback = new DomainBaselineInput("", domain.SendingProhibited, domain.ReceivingProhibited,
            domain.RequireDmarcReporting, fallbackReports, null, null);
        return DomainBaselinePreview.Resolve(overrides, domain.DomainBaseline,
            domain.Groups.Where(g => g.DomainBaseline is not null).Select(g => (g.Name, g.DomainBaseline!)), fallback);
    }
}
