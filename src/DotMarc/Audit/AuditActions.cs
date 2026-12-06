namespace DotMarc.Audit;

/// <summary>Every action the audit log records. These codes are stored, so they must never change once shipped.</summary>
public static class AuditActions
{
    public const string DomainAdded = "domain.added";
    public const string DomainRemoved = "domain.removed";
    public const string DomainMonitoringChanged = "domain.monitoring_changed";
    public const string DomainMailExpectationsChanged = "domain.mail_expectations_changed";
    public const string DomainHaloClientChanged = "domain.halo_client_changed";
    public const string DomainPsaCompanyChanged = "domain.psa_company_changed";
    public const string DomainMtaStsChanged = "domain.mta_sts_changed";
    public const string DomainDkimSelectorsChanged = "domain.dkim_selectors_changed";
    public const string DomainDkimRecordsChanged = "domain.dkim_records_changed";
    public const string DkimIntentConfirmed = "baseline.dkim_intent_confirmed";
    public const string DmarcIntentConfirmed = "baseline.dmarc_intent_confirmed";
    public const string DomainsReordered = "domains.reordered";
    public const string DomainsImported = "domains.imported";
    public const string DomainGroupsChanged = "domain.groups_changed";
    public const string DomainTagsChanged = "domain.tags_changed";
    public const string GroupAdded = "group.added";
    public const string GroupRenamed = "group.renamed";
    public const string GroupRemoved = "group.removed";
    public const string GroupHaloClientChanged = "group.halo_client_changed";
    public const string GroupPsaCompanyChanged = "group.psa_company_changed";
    public const string TagAdded = "tag.added";
    public const string TagUpdated = "tag.updated";
    public const string TagRemoved = "tag.removed";
    public const string RoleAdded = "role.added";
    public const string RoleUpdated = "role.updated";
    public const string RoleRemoved = "role.removed";
    public const string AccessGranted = "access.granted";
    public const string AccessUpdated = "access.updated";
    public const string AccessRevoked = "access.revoked";
    public const string ApiKeyCreated = "api_key.created";
    public const string ApiKeyRevoked = "api_key.revoked";
    public const string TicketRuleGlobalChanged = "ticket_rule.global_changed";
    public const string TicketRuleGroupChanged = "ticket_rule.group_changed";
    public const string AlertAcknowledged = "alert.acknowledged";
    public const string AccessClientPortalChanged = "access.client_portal_changed";
    public const string AlertResolvedByTicket = "alert.resolved_by_ticket";
    public const string NotificationSettingsSaved = "settings.notifications.saved";
    public const string HaloSettingsSaved = "settings.halo.saved";
    public const string ConnectWiseSettingsSaved = "settings.connectwise.saved";
    public const string AutotaskSettingsSaved = "settings.autotask.saved";
    public const string SuperOpsSettingsSaved = "settings.superops.saved";
    public const string SuperOpsIntegrationTested = "superops.integration_tested";
    public const string NinjaOneSettingsSaved = "settings.ninjaone.saved";
    public const string NinjaOneConnected = "ninjaone.connected";
    public const string NinjaOneDisconnected = "ninjaone.disconnected";
    public const string NinjaOneConnectionLost = "ninjaone.connection_lost";
    public const string NinjaOneIntegrationTested = "ninjaone.integration_tested";
    public const string BrandingSettingsSaved = "settings.branding.saved";
    public const string EmailSettingsSaved = "settings.email.saved";
    public const string ReportSettingsSaved = "settings.reports.saved";
    public const string GroupReportScheduleChanged = "group.report_schedule_changed";
    public const string ClientReportSent = "group.report_sent";
    public const string GroupBrandingChanged = "group.branding_changed";
    public const string CloudflareDnsSettingsSaved = "settings.cloudflare_dns.saved";
    public const string AzureDnsSettingsSaved = "settings.azure_dns.saved";
    public const string GoogleCloudDnsSettingsSaved = "settings.google_cloud_dns.saved";
    public const string DnsRecordSettingsSaved = "settings.dns_records.saved";
    public const string DmarcTargetSaved = "baseline.dmarc_target_saved";
    public const string DomainIntentProfileSaved = "baseline.intent_profile_saved";
    public const string DomainBaselineSaved = "baseline.definition_saved";
    public const string AuditSettingsSaved = "settings.audit.saved";
    public const string DnsPushed = "dns.pushed";
    public const string DnsPushFailed = "dns.push_failed";
    public const string DnsPushBatchStarted = "dns.push_batch_started";
    public const string HaloIntegrationTested = "halo.integration_tested";
    public const string ConnectWiseIntegrationTested = "connectwise.integration_tested";
    public const string AutotaskIntegrationTested = "autotask.integration_tested";
    public const string AutotaskZoneCleared = "autotask.zone_cleared";
    public const string HaloSignInCleared = "halo.sign_in_cleared";
    public const string AuditExported = "audit.exported";
    public const string SignInSucceeded = "signin.succeeded";
    public const string SignInRefused = "signin.refused";
    public const string PageViewed = "page.viewed";
    public const string SenderDecisionChanged = "sender.decision_changed";
    public const string AlertRuleCreated = "alert_rule.created";
    public const string AlertRuleChanged = "alert_rule.changed";
    public const string AlertRuleDeleted = "alert_rule.deleted";
    public const string AlertRuleMoved = "alert_rule.moved";
    public const string AlertRuleReset = "alert_rule.reset";
    public const string AlertRuleScopePruned = "alert_rule.scope_pruned";
    public const string AlertDestinationCreated = "alert_destination.created";
    public const string AlertDestinationChanged = "alert_destination.changed";
    public const string AlertDestinationDeleted = "alert_destination.deleted";

    /// <summary>Every action with a short label, for the Action filter on the Audit log page.</summary>
    public static IReadOnlyList<(string Action, string Label)> All { get; } =
    [
        (DomainAdded, "Domain added"),
        (DomainRemoved, "Domain removed"),
        (DomainMonitoringChanged, "Domain monitoring changed"),
        (DomainIntentProfileSaved, "Domain intent profile saved"),
        (DomainBaselineSaved, "Domain baseline definition saved"),
        (DomainHaloClientChanged, "Domain Halo client changed"),
        (DomainPsaCompanyChanged, "Domain PSA company changed"),
        (DomainMtaStsChanged, "Domain MTA-STS changed"),
        (DomainDkimSelectorsChanged, "Domain DKIM selectors changed"),
        (DomainDkimRecordsChanged, "Domain DKIM records changed"),
        (DkimIntentConfirmed, "DKIM intent confirmed"),
        (DmarcIntentConfirmed, "DMARC intent confirmed"),
        (DomainsReordered, "Domains reordered"),
        (DomainsImported, "Domains imported"),
        (DomainGroupsChanged, "Domain groups changed"),
        (DomainTagsChanged, "Domain tags changed"),
        (GroupAdded, "Group added"),
        (GroupRenamed, "Group renamed"),
        (GroupRemoved, "Group removed"),
        (GroupHaloClientChanged, "Group Halo client changed"),
        (GroupPsaCompanyChanged, "Group PSA company changed"),
        (TagAdded, "Tag added"),
        (TagUpdated, "Tag updated"),
        (TagRemoved, "Tag removed"),
        (RoleAdded, "Role added"),
        (RoleUpdated, "Role updated"),
        (RoleRemoved, "Role removed"),
        (AccessGranted, "Access granted"),
        (AccessUpdated, "Access updated"),
        (AccessRevoked, "Access revoked"),
        (ApiKeyCreated, "API key created"),
        (ApiKeyRevoked, "API key revoked"),
        (TicketRuleGlobalChanged, "Ticket rule changed"),
        (TicketRuleGroupChanged, "Group ticket rule changed"),
        (AlertAcknowledged, "Alert acknowledged"),
        (AccessClientPortalChanged, "Client portal access changed"),
        (AlertResolvedByTicket, "Alert resolved by a closed PSA ticket"),
        (NotificationSettingsSaved, "Notification settings saved"),
        (HaloSettingsSaved, "HaloPSA settings saved"),
        (ConnectWiseSettingsSaved, "ConnectWise settings saved"),
        (AutotaskSettingsSaved, "Autotask settings saved"),
        (SuperOpsSettingsSaved, "SuperOps settings saved"),
        (SuperOpsIntegrationTested, "SuperOps integration tested"),
        (NinjaOneSettingsSaved, "NinjaOne settings saved"),
        (NinjaOneConnected, "NinjaOne connected"),
        (NinjaOneDisconnected, "NinjaOne disconnected"),
        (NinjaOneConnectionLost, "NinjaOne connection lost"),
        (NinjaOneIntegrationTested, "NinjaOne integration tested"),
        (BrandingSettingsSaved, "Branding saved"),
        (EmailSettingsSaved, "Email settings saved"),
        (ReportSettingsSaved, "Report settings saved"),
        (GroupReportScheduleChanged, "Group report schedule changed"),
        (ClientReportSent, "Client report sent"),
        (GroupBrandingChanged, "Group branding changed"),
        (CloudflareDnsSettingsSaved, "Cloudflare DNS settings saved"),
        (AzureDnsSettingsSaved, "Azure DNS settings saved"),
        (GoogleCloudDnsSettingsSaved, "Google Cloud DNS settings saved"),
        (DnsRecordSettingsSaved, "DNS record settings saved"),
        (DmarcTargetSaved, "DMARC target saved"),
        (AuditSettingsSaved, "Audit retention changed"),
        (DnsPushed, "DNS records pushed"),
        (DnsPushFailed, "DNS push failed partway"),
        (DnsPushBatchStarted, "DNS push batch started"),
        (HaloIntegrationTested, "HaloPSA integration tested"),
        (ConnectWiseIntegrationTested, "ConnectWise integration tested"),
        (AutotaskIntegrationTested, "Autotask integration tested"),
        (AutotaskZoneCleared, "Autotask zone cleared"),
        (HaloSignInCleared, "HaloPSA sign-in cleared"),
        (AuditExported, "Audit log exported"),
        (SignInSucceeded, "Signed in"),
        (SignInRefused, "Sign-in refused"),
        (PageViewed, "Page viewed"),
        (SenderDecisionChanged, "Sender decision changed"),
        (AlertRuleCreated, "Alert rule created"),
        (AlertRuleChanged, "Alert rule changed"),
        (AlertRuleDeleted, "Alert rule deleted"),
        (AlertRuleMoved, "Alert rule moved"),
        (AlertRuleReset, "Alert rule reset to default"),
        (AlertRuleScopePruned, "Alert rule scope cleaned up"),
        (AlertDestinationCreated, "Alert destination created"),
        (AlertDestinationChanged, "Alert destination changed"),
        (AlertDestinationDeleted, "Alert destination deleted"),
    ];
}
