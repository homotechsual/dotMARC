namespace DotMarc.Data;

// ExpectRegularReports is the legacy monitoring switch. Override updates are opt-in so older callers preserve the saved override.
public sealed record DomainMailExpectations(
    bool SendingProhibited, bool ReceivingProhibited, bool RequireDmarcReporting, bool ExpectRegularReports,
    bool UpdateExpectRegularReportsOverride = false, bool? ExpectRegularReportsOverride = null,
    bool UpdateSendingOverride = true, bool UpdateReceivingOverride = true, bool UpdateReportingOverride = true,
    bool UseNullableOverrides = false, bool? SendingOverride = null, bool? ReceivingOverride = null, bool? ReportingOverride = null);
