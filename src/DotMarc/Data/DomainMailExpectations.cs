namespace DotMarc.Data;

public sealed record DomainMailExpectations(
    bool SendingProhibited, bool ReceivingProhibited, bool RequireDmarcReporting, bool ExpectRegularReports);
