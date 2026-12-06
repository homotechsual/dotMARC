namespace DotMarc.DnsPush;

public static class DnsPushBatchPresentation
{
    public static string Label(DnsPushBatchDomain row) => row.Status switch
    {
        DnsPushBatchDomainStatus.Planned => row.Included ? "Waiting" : "Excluded",
        DnsPushBatchDomainStatus.Pushed => "Pushed",
        DnsPushBatchDomainStatus.NothingToChange => "Already correct",
        DnsPushBatchDomainStatus.Refused => "Needs attention",
        DnsPushBatchDomainStatus.ChangedSinceReview => "Changed since review",
        DnsPushBatchDomainStatus.ZoneNotFound => "Zone not found",
        DnsPushBatchDomainStatus.FailedAfterChange => "Failed after changing DNS",
        DnsPushBatchDomainStatus.NotAttempted => "Not attempted",
        _ => "Failed"
    };

    public static string Explain(DnsPushBatchDomain row) => row.Detail switch
    {
        "report-address-conflict" => "Groups specify conflicting report addresses. Set a domain override and create a fresh review.",
        "dmarc-override-conflict" => "Groups specify conflicting DMARC record tags. Set a domain override or resolve the group conflict before pushing.",
        "dmarc-policy-weakened" => "The np override would weaken the existing or target policy. Change the override before pushing.",
        "not-found" => "The domain is no longer available.",
        "zone-not-found" => "This provider does not host the domain's current DNS zone.",
        "unmergeable" => "The record needs manual review before it can be changed safely.",
        "dkim-unconfigured" => "No selector records are configured for this domain. Configure its own DKIM records before retrying.",
        "dkim-incomplete" => "Some selectors have no domain-specific record value. Configure those records before retrying.",
        "dkim-ambiguous" => "A selector has multiple TXT records. Resolve the conflicting records before retrying.",
        "dkim-sending" => "The domain is configured not to send, or its sending expectations conflict. Review its baseline before pushing DKIM.",
        "provider-unavailable" => "No configured DNS provider is available for this domain. Review and update its DNS manually.",
        "domain-override" => "This domain has its own DMARC target or baseline, so the group change does not override or push it.",
        "dkim-domain-override" => "This domain has its own DKIM selectors, so the group change does not override or push it.",
        "group-membership-changed" => "This domain is no longer in the reviewed group. Review it in its current scope instead.",
        "invalid-review" => "The saved review could not be read. Create a fresh review.",
        "error" => "Could not complete this operation. Check current DNS before retrying.",
        { Length: > 0 } detail => detail,
        _ => row.Status switch
        {
            DnsPushBatchDomainStatus.Planned => row.Included ? "Included in the reviewed push." : "This domain will not be pushed.",
            DnsPushBatchDomainStatus.Pushed => "Provider accepted the records. DNS propagation and verification are still pending.",
            DnsPushBatchDomainStatus.NothingToChange => "DNS already matches this plan.",
            DnsPushBatchDomainStatus.ChangedSinceReview => "DNS or settings changed. Nothing was pushed; create a fresh review.",
            DnsPushBatchDomainStatus.FailedAfterChange => "DNS may have missing or duplicate records. Check the provider before retrying.",
            DnsPushBatchDomainStatus.NotAttempted => "The batch stopped before this domain was pushed.",
            _ => "Check this domain's DNS and create a fresh review."
        }
    };
}
