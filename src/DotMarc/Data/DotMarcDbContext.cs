using System.Text.Json;
using DotMarc.Audit;
using DotMarc.Notifications;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace DotMarc.Data;

public sealed class DotMarcDbContext : DbContext, IDataProtectionKeyContext
{
    public DotMarcDbContext(DbContextOptions<DotMarcDbContext> options) : base(options)
    {
    }

    public DbSet<Domain> Domains => Set<Domain>();
    public DbSet<ReturnPathSpfCheck> ReturnPathSpfChecks => Set<ReturnPathSpfCheck>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<ReportRecord> ReportRecords => Set<ReportRecord>();
    public DbSet<ReportRecordAuthDetail> ReportRecordAuthDetails => Set<ReportRecordAuthDetail>();
    public DbSet<ReportRecordPolicyOverrideReason> ReportRecordPolicyOverrideReasons => Set<ReportRecordPolicyOverrideReason>();
    public DbSet<TlsrptReport> TlsrptReports => Set<TlsrptReport>();
    public DbSet<TlsrptReportPolicy> TlsrptReportPolicies => Set<TlsrptReportPolicy>();
    public DbSet<TlsrptFailureDetail> TlsrptFailureDetails => Set<TlsrptFailureDetail>();
    public DbSet<ParseFailure> ParseFailures => Set<ParseFailure>();
    public DbSet<ProcessedMessage> ProcessedMessages => Set<ProcessedMessage>();
    public DbSet<PollCycle> PollCycles => Set<PollCycle>();
    public DbSet<PollCycleDailySummary> PollCycleDailySummaries => Set<PollCycleDailySummary>();
    public DbSet<Group> Groups => Set<Group>();
    public DbSet<DotMarc.Baselines.DomainBaseline> DomainBaselines => Set<DotMarc.Baselines.DomainBaseline>();
    public DbSet<Tag> Tags => Set<Tag>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<UserAccess> UserAccesses => Set<UserAccess>();
    public DbSet<UserDashboardPreference> UserDashboardPreferences => Set<UserDashboardPreference>();
    public DbSet<SenderDecision> SenderDecisions => Set<SenderDecision>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<IpInfo> IpInfos => Set<IpInfo>();
    public DbSet<IpRange> IpRanges => Set<IpRange>();
    public DbSet<AlertEvent> AlertEvents => Set<AlertEvent>();
    public DbSet<AlertTicketDelivery> AlertTicketDeliveries => Set<AlertTicketDelivery>();
    public DbSet<AlertTicketRule> AlertTicketRules => Set<AlertTicketRule>();
    public DbSet<AlertRule> AlertRules => Set<AlertRule>();
    public DbSet<AlertRuleScopeEntry> AlertRuleScopeEntries => Set<AlertRuleScopeEntry>();
    public DbSet<AlertRulePsa> AlertRulePsas => Set<AlertRulePsa>();
    public DbSet<AlertDestination> AlertDestinations => Set<AlertDestination>();
    public DbSet<AlertRuleDestination> AlertRuleDestinations => Set<AlertRuleDestination>();
    public DbSet<AlertRuleEscalationDestination> AlertRuleEscalationDestinations => Set<AlertRuleEscalationDestination>();
    public DbSet<DotMarc.Psa.PsaCompanyLink> PsaCompanyLinks => Set<DotMarc.Psa.PsaCompanyLink>();
    public DbSet<DotMarc.Psa.AlertTicket> AlertTickets => Set<DotMarc.Psa.AlertTicket>();
    public DbSet<DotMarc.DnsPush.DnsPushBatch> DnsPushBatches => Set<DotMarc.DnsPush.DnsPushBatch>();
    public DbSet<DotMarc.DnsPush.DnsPushBatchDomain> DnsPushBatchDomains => Set<DotMarc.DnsPush.DnsPushBatchDomain>();
    public DbSet<DomainAlertState> DomainAlertStates => Set<DomainAlertState>();
    public DbSet<DomainDkimRecord> DomainDkimRecords => Set<DomainDkimRecord>();
    public DbSet<DnsRecordSettings> DnsRecordSettings => Set<DnsRecordSettings>();
    public DbSet<NotificationSettings> NotificationSettings => Set<NotificationSettings>();
    public DbSet<HaloPsaSettings> HaloPsaSettings => Set<HaloPsaSettings>();
    public DbSet<DotMarc.Psa.ConnectWise.ConnectWiseSettings> ConnectWiseSettings => Set<DotMarc.Psa.ConnectWise.ConnectWiseSettings>();
    public DbSet<DotMarc.Psa.Autotask.AutotaskSettings> AutotaskSettings => Set<DotMarc.Psa.Autotask.AutotaskSettings>();
    public DbSet<DotMarc.Psa.SuperOps.SuperOpsSettings> SuperOpsSettings => Set<DotMarc.Psa.SuperOps.SuperOpsSettings>();
    public DbSet<DotMarc.Psa.NinjaOne.NinjaOneSettings> NinjaOneSettings => Set<DotMarc.Psa.NinjaOne.NinjaOneSettings>();
    public DbSet<EncryptedSecret> EncryptedSecrets => Set<EncryptedSecret>();
    public DbSet<CloudflareDnsSettings> CloudflareDnsSettings => Set<CloudflareDnsSettings>();
    public DbSet<AzureDnsSettings> AzureDnsSettings => Set<AzureDnsSettings>();
    public DbSet<GoogleCloudDnsSettings> GoogleCloudDnsSettings => Set<GoogleCloudDnsSettings>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<AuditSettings> AuditSettings => Set<AuditSettings>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<DotMarc.Portal.BrandingSettings> BrandingSettings => Set<DotMarc.Portal.BrandingSettings>();
    public DbSet<DotMarc.Portal.BrandingImage> BrandingImages => Set<DotMarc.Portal.BrandingImage>();
    public DbSet<DotMarc.Portal.GroupBranding> GroupBrandings => Set<DotMarc.Portal.GroupBranding>();
    public DbSet<DotMarc.Email.EmailSettings> EmailSettings => Set<DotMarc.Email.EmailSettings>();
    public DbSet<DotMarc.Reporting.ClientReports.ReportSettings> ReportSettings => Set<DotMarc.Reporting.ClientReports.ReportSettings>();
    public DbSet<DotMarc.Reporting.ClientReports.GroupReportSchedule> GroupReportSchedules => Set<DotMarc.Reporting.ClientReports.GroupReportSchedule>();
    public DbSet<DotMarc.Reporting.ClientReports.ClientReportDelivery> ClientReportDeliveries => Set<DotMarc.Reporting.ClientReports.ClientReportDelivery>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<DotMarc.Baselines.DomainBaseline>(entity =>
        {
            entity.Property(baseline => baseline.Name).HasMaxLength(128);
            entity.HasIndex(baseline => baseline.Name).IsUnique();
            entity.Property(baseline => baseline.SystemIntentProfile).HasConversion<string>().HasMaxLength(16);
            entity.HasIndex(baseline => baseline.SystemIntentProfile).IsUnique()
                .HasFilter("\"SystemIntentProfile\" IS NOT NULL");
            entity.Property(baseline => baseline.TargetDmarcPolicy).HasConversion<string>();
            entity.Property(baseline => baseline.TargetDmarcSubdomainPolicy).HasConversion<string>();
        });
        modelBuilder.Entity<ReturnPathSpfCheck>(entity =>
        {
            entity.HasIndex(check => new { check.DomainId, check.Name }).IsUnique();
            entity.Property(check => check.Status).HasConversion<string>();
            entity.HasOne(check => check.Domain).WithMany().HasForeignKey(check => check.DomainId).OnDelete(DeleteBehavior.Cascade);
        });
        modelBuilder.Entity<Domain>(entity =>
        {
            entity.HasOne(d => d.DomainBaseline).WithMany().HasForeignKey(d => d.DomainBaselineId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(d => d.Name).IsUnique();
            entity.Property(d => d.IntentProfile).HasConversion<string>().HasMaxLength(16);
            entity.Property(d => d.DmarcCheckStatus).HasConversion<string>();
            entity.Property(d => d.TlsrptCheckStatus).HasConversion<string>();
            entity.Property(d => d.MtaStsStatus).HasConversion<string>();
            entity.Property(d => d.MtaStsMode).HasConversion<string>();
            entity.Property(d => d.DmarcAuthorizationCheckStatus).HasConversion<string>();
            entity.Property(d => d.SpfCheckStatus).HasConversion<string>();
            entity.Property(d => d.MxCheckStatus).HasConversion<string>();
            entity.Property(d => d.DkimCheckStatus).HasConversion<string>();
            entity.Property(d => d.DnsProvider).HasConversion<string>();
            entity.Property(d => d.DmarcPolicy).HasConversion<string>();
            entity.Property(d => d.DmarcSubdomainPolicy).HasConversion<string>();
            entity.Property(d => d.DmarcNonExistentSubdomainPolicy).HasConversion<string>();
            entity.Property(d => d.TargetDmarcPolicy).HasConversion<string>();
            entity.Property(d => d.AdditionalRuaAddress).HasMaxLength(DotMarc.Notifications.DnsRecordSettings.MaxAdditionalRuaAddressLength);
            entity.Property(d => d.TargetDmarcSubdomainPolicy).HasConversion<string>();

            // Without an explicit ValueComparer, EF Core's default comparer generation for a
            // List<string> behind a value converter throws at runtime ("cannot be used as a
            // primitive collection") the first time an entity with this property is tracked - see
            // Role.Permissions below for the same pattern with a List<Permission>.
            entity.Property(d => d.MtaStsMxHosts)
                .HasConversion(
                    hosts => hosts.ToArray(),
                    stored => stored.ToList())
                .Metadata.SetValueComparer(new ValueComparer<List<string>>(
                    (a, b) => (a ?? new()).SequenceEqual(b ?? new()),
                    c => c.Aggregate(0, (hash, h) => HashCode.Combine(hash, h)),
                    c => c.ToList()));

            entity.Property(d => d.DmarcRecords)
                .HasConversion(
                    records => records.ToArray(),
                    stored => stored.ToList())
                .Metadata.SetValueComparer(new ValueComparer<List<string>>(
                    (a, b) => (a ?? new()).SequenceEqual(b ?? new()),
                    c => c.Aggregate(0, (hash, h) => HashCode.Combine(hash, h)),
                    c => c.ToList()));

            entity.Property(d => d.DmarcProblems)
                .HasConversion(
                    problems => problems.ToArray(),
                    stored => stored.ToList())
                .Metadata.SetValueComparer(new ValueComparer<List<string>>(
                    (a, b) => (a ?? new()).SequenceEqual(b ?? new()),
                    c => c.Aggregate(0, (hash, h) => HashCode.Combine(hash, h)),
                    c => c.ToList()));

            entity.Property(d => d.DkimSelectors)
                .HasConversion(
                    selectors => selectors.ToArray(),
                    stored => stored.ToList())
                .Metadata.SetValueComparer(new ValueComparer<List<string>>(
                    (a, b) => (a ?? new()).SequenceEqual(b ?? new()),
                    c => c.Aggregate(0, (hash, h) => HashCode.Combine(hash, h)),
                    c => c.ToList()));

            entity.Property(d => d.DnsNameservers)
                .HasConversion(
                    nameservers => nameservers.ToArray(),
                    stored => stored.ToList())
                .Metadata.SetValueComparer(new ValueComparer<List<string>>(
                    (a, b) => (a ?? new()).SequenceEqual(b ?? new()),
                    c => c.Aggregate(0, (hash, h) => HashCode.Combine(hash, h)),
                    c => c.ToList()));
        });
        modelBuilder.Entity<Group>().HasOne(group => group.DomainBaseline).WithMany()
            .HasForeignKey(group => group.DomainBaselineId).OnDelete(DeleteBehavior.Restrict);

        modelBuilder.Entity<Report>(entity =>
        {
            entity.HasOne(r => r.Domain)
                .WithMany(d => d.Reports)
                .HasForeignKey(r => r.DomainId)
                .OnDelete(DeleteBehavior.Cascade);

            // One row per (domain, reporting org, report id): a report is re-ingested if the
            // mailbox message that produced it gets re-processed (e.g. it was stored successfully
            // but MarkAsReadAsync failed before the message could be marked read) - this index,
            // paired with PollingService's own pre-insert duplicate check, keeps that safe rather
            // than silently double-counting volume.
            entity.HasIndex(r => new { r.DomainId, r.ReportingOrg, r.ReportId }).IsUnique();

            // Partial index: keeps the leader-locked auth-detail backfill cycle's "find rows still
            // needing backfill" query cheap forever. Once the one-time historical backfill catches
            // up, only genuinely-unbackfilled rows are ever indexed, so this stays small regardless
            // of how large Reports grows overall.
            entity.HasIndex(r => r.AuthDetailBackfilledUtc).HasFilter("\"AuthDetailBackfilledUtc\" IS NULL");

            // The raw XML is the same row, mapped as a separate entity (table splitting) so it is
            // only read when a query includes it. Every report has one, hence required.
            entity.HasOne(r => r.Raw)
                .WithOne()
                .HasForeignKey<ReportRawXml>(raw => raw.Id);
            entity.Navigation(r => r.Raw).IsRequired();
        });

        modelBuilder.Entity<ReportRawXml>(entity =>
        {
            entity.ToTable("Reports");
            entity.HasKey(raw => raw.Id);
            entity.Property(raw => raw.Xml).HasColumnName("RawXml");
        });

        modelBuilder.Entity<ReportRecord>(entity =>
        {
            entity.HasOne(r => r.Report)
                .WithMany(r => r.Records)
                .HasForeignKey(r => r.ReportId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(r => r.Disposition).HasConversion<string>();
            entity.Property(r => r.SpfResult).HasConversion<string>();
            entity.Property(r => r.DkimResult).HasConversion<string>();

            // Supports the leader-locked IP enrichment cycle's SELECT DISTINCT SourceIp scan over
            // ReportRecords, which grows continuously with report volume.
            entity.HasIndex(r => r.SourceIp);
        });

        modelBuilder.Entity<ReportRecordAuthDetail>(entity =>
        {
            entity.HasOne(d => d.ReportRecord)
                .WithMany(r => r.AuthDetails)
                .HasForeignKey(d => d.ReportRecordId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(d => d.Mechanism).HasConversion<string>();
            entity.Property(d => d.Result).HasConversion<string>();
        });

        modelBuilder.Entity<ReportRecordPolicyOverrideReason>(entity =>
        {
            entity.HasOne(o => o.ReportRecord)
                .WithMany(r => r.OverrideReasons)
                .HasForeignKey(o => o.ReportRecordId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.Property(o => o.Type).HasConversion<string>();
        });

        modelBuilder.Entity<TlsrptReport>(entity =>
        {
            entity.HasOne(report => report.Domain).WithMany(domain => domain.TlsrptReports).HasForeignKey(report => report.DomainId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(report => new { report.DomainId, report.ReportingOrg, report.ReportId }).IsUnique();
        });

        modelBuilder.Entity<TlsrptReportPolicy>(entity =>
        {
            entity.HasOne(policy => policy.TlsrptReport).WithMany(report => report.Policies).HasForeignKey(policy => policy.TlsrptReportId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TlsrptFailureDetail>(entity =>
        {
            entity.HasOne(detail => detail.TlsrptReportPolicy).WithMany(policy => policy.FailureDetails).HasForeignKey(detail => detail.TlsrptReportPolicyId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ParseFailure>(entity =>
        {
            entity.HasIndex(f => f.GraphMessageId).IsUnique();
        });

        modelBuilder.Entity<ProcessedMessage>(entity =>
        {
            entity.HasIndex(m => m.GraphMessageId).IsUnique();
        });

        modelBuilder.Entity<PollCycle>(entity =>
        {
            entity.HasIndex(p => p.PolledUtc);
        });

        modelBuilder.Entity<PollCycleDailySummary>(entity =>
        {
            entity.HasIndex(d => d.Date).IsUnique();
        });

        modelBuilder.Entity<Group>(entity =>
        {
            entity.Property(g => g.IntentProfile).HasConversion<string>().HasMaxLength(16);
            entity.HasIndex(g => g.Name).IsUnique();
            entity.Property(g => g.TargetDmarcPolicy).HasConversion<string>();
            entity.Property(g => g.AdditionalRuaAddress).HasMaxLength(DotMarc.Notifications.DnsRecordSettings.MaxAdditionalRuaAddressLength);
            entity.Property(g => g.TargetDmarcSubdomainPolicy).HasConversion<string>();
            entity.Property(g => g.DkimSelectors)
                .HasConversion(selectors => selectors.ToArray(), stored => stored.ToList())
                .Metadata.SetValueComparer(new ValueComparer<List<string>>(
                    (a, b) => (a ?? new()).SequenceEqual(b ?? new()),
                    selectors => selectors.Aggregate(0, (hash, value) => HashCode.Combine(hash, value)),
                    selectors => selectors.ToList()));
        });

        modelBuilder.Entity<Tag>(entity =>
        {
            entity.HasIndex(t => t.Name).IsUnique().HasFilter("\"SystemIntentProfile\" IS NULL");
            entity.HasIndex(t => t.SystemIntentProfile).IsUnique().HasFilter("\"SystemIntentProfile\" IS NOT NULL");
            entity.Property(t => t.SystemIntentProfile).HasConversion<string>().HasMaxLength(16);
            entity.Property(t => t.Color).HasConversion<string>();
        });

        // The join is a view: database cascades remove only manual memberships from its backing
        // table, while derived memberships disappear automatically with their domain.
        modelBuilder.Entity<Domain>().HasMany(domain => domain.Tags).WithMany(tag => tag.Domains)
            .UsingEntity<Dictionary<string, object>>("DomainTag",
                right => right.HasOne<Tag>().WithMany().HasForeignKey("TagsId").OnDelete(DeleteBehavior.ClientNoAction),
                left => left.HasOne<Domain>().WithMany().HasForeignKey("DomainsId").OnDelete(DeleteBehavior.ClientNoAction));

        modelBuilder.Entity<Role>(entity =>
        {
            entity.HasIndex(r => r.Name).IsUnique();

            // Without an explicit ValueComparer, EF Core's default comparer generation for a
            // List<TEnum> behind a value converter throws at runtime ("cannot be used as a
            // primitive collection") the first time an entity with this property is tracked - 
            // it isn't just the cosmetic warning it looks like from the model-validation log.
            entity.Property(r => r.Permissions)
                .HasConversion(
                    permissions => permissions.Select(p => p.ToString()).ToArray(),
                    stored => stored.Select(s => Enum.Parse<Permission>(s)).ToList())
                .Metadata.SetValueComparer(new ValueComparer<List<Permission>>(
                    (a, b) => (a ?? new()).SequenceEqual(b ?? new()),
                    c => c.Aggregate(0, (hash, p) => HashCode.Combine(hash, p)),
                    c => c.ToList()));
        });

        modelBuilder.Entity<UserDashboardPreference>(entity =>
        {
            entity.HasIndex(p => p.UserKey).IsUnique();
            entity.Property(p => p.UserKey).HasMaxLength(UserDashboardPreference.MaxUserKeyLength);
        });

        modelBuilder.Entity<SenderDecision>(entity =>
        {
            entity.Property(d => d.Scope).HasConversion<string>().HasMaxLength(16);
            entity.Property(d => d.Kind).HasConversion<string>().HasMaxLength(16);
            entity.Property(d => d.Status).HasConversion<string>().HasMaxLength(16);
            entity.Property(d => d.Key).HasMaxLength(SenderDecision.MaxKeyLength);
            entity.Property(d => d.Note).HasMaxLength(SenderDecision.MaxNoteLength);
            entity.Property(d => d.DecidedBy).HasMaxLength(UserDashboardPreference.MaxUserKeyLength);
            entity.Property(d => d.DecidedByName).HasMaxLength(UserDashboardPreference.MaxUserKeyLength);

            // One decision per sender at each owner. Nulls count as equal, so there is only one baseline row per sender.
            entity.HasIndex(d => new { d.Scope, d.GroupId, d.DomainId, d.Kind, d.Key }).IsUnique().AreNullsDistinct(false);

            entity.HasOne<Domain>().WithMany().HasForeignKey(d => d.DomainId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Group>().WithMany().HasForeignKey(d => d.GroupId).OnDelete(DeleteBehavior.Cascade);

            entity.ToTable(table =>
            {
                table.HasCheckConstraint(
                    "CK_SenderDecisions_ScopeOwner",
                    "(\"Scope\" = 'Baseline' AND \"GroupId\" IS NULL AND \"DomainId\" IS NULL) " +
                    "OR (\"Scope\" = 'Group' AND \"GroupId\" IS NOT NULL AND \"DomainId\" IS NULL) " +
                    "OR (\"Scope\" = 'Domain' AND \"DomainId\" IS NOT NULL AND \"GroupId\" IS NULL)");
                table.HasCheckConstraint("CK_SenderDecisions_IpOnlyOnDomains", "\"Kind\" <> 'Ip' OR \"Scope\" = 'Domain'");
            });
        });

        modelBuilder.Entity<UserAccess>(entity =>
        {
            entity.HasIndex(u => u.Email).IsUnique();
            entity.HasOne(u => u.Role)
                .WithMany()
                .HasForeignKey(u => u.RoleId)
                .OnDelete(DeleteBehavior.Restrict);

            // Group has no reciprocal navigation back to UserAccess (unlike Domain.Groups /
            // Group.Domains, which are bidirectional), so EF Core's implicit many-to-many
            // convention does not apply here - left unconfigured, EF instead infers a one-to-many
            // and adds a UserAccessId column directly onto the existing Groups table, which is
            // both the wrong cardinality (a Group must be scopable by more than one UserAccess)
            // and an unwanted change to an existing table. Configuring it explicitly with its own
            // join table avoids both problems.
            entity.HasMany(u => u.ScopedGroups)
                .WithMany()
                .UsingEntity("UserAccessScopedGroups");
        });

        modelBuilder.Entity<ApiKey>(entity =>
        {
            entity.Property(key => key.Name).HasMaxLength(ApiKeyManagementService.MaximumNameLength);
            entity.Property(key => key.Prefix).HasMaxLength(16);
            entity.Property(key => key.Hash).HasMaxLength(64);
            entity.Property(key => key.CreatedBy).HasMaxLength(256);
            entity.Property(key => key.RevokedBy).HasMaxLength(256);
            entity.HasIndex(key => key.Hash).IsUnique();
            // Names are unique among keys still in use, ignoring case, so a revoked key's name can be reused. EF can't model
            // an index on lower("Name"), so the AddApiKeyNameCaseInsensitiveIndex migration creates it in SQL.
            // Keys still in use block deleting their role (RoleManagementService checks first); revoked keys keep their
            // row for the record and lose the role.
            entity.HasOne(key => key.Role).WithMany().HasForeignKey(key => key.RoleId).OnDelete(DeleteBehavior.SetNull);
            // Group has no navigation back to ApiKey, so the join table is configured explicitly, as for UserAccess.
            entity.HasMany(key => key.ScopedGroups).WithMany().UsingEntity("ApiKeyScopedGroups");
        });

        modelBuilder.Entity<IpInfo>(entity =>
        {
            entity.HasKey(i => i.Ip);
            entity.Property(i => i.Ip).HasMaxLength(45); // enough for a full IPv6 address
            entity.Property(i => i.Status).HasConversion<string>();
        });

        modelBuilder.Entity<IpRange>(entity =>
        {
            entity.HasKey(r => new { r.RangeStart, r.RangeEnd });
            entity.Property(r => r.RangeStart).HasMaxLength(45); // enough for a full IPv6 address
            entity.Property(r => r.RangeEnd).HasMaxLength(45);
        });

        modelBuilder.Entity<AlertEvent>(entity =>
        {
            entity.HasIndex(e => new { e.DomainName, e.AlertType, e.CreatedUtc });
            entity.HasIndex(e => new { e.DomainName, e.AlertType, e.AlertRuleId });
            // Deleting a rule keeps the alerts it raised: they are history.
            entity.HasOne<AlertRule>().WithMany().HasForeignKey(e => e.AlertRuleId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(e => e.TicketDelivery).WithOne().HasForeignKey<AlertTicketDelivery>(delivery => delivery.AlertEventId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AlertTicketDelivery>(entity =>
        {
            entity.HasKey(delivery => delivery.AlertEventId);
            entity.Property(delivery => delivery.Trigger).HasConversion<string>().HasMaxLength(20);
            entity.Property(delivery => delivery.State).HasConversion<string>().HasMaxLength(20);
            entity.Property(delivery => delivery.Failure).HasMaxLength(500);
            entity.HasIndex(delivery => delivery.State);
        });

        modelBuilder.Entity<AlertRule>(entity =>
        {
            entity.Property(rule => rule.Kind).HasMaxLength(100);
            entity.Property(rule => rule.Name).HasMaxLength(200);
            entity.Property(rule => rule.Severity).HasMaxLength(20);
            entity.Property(rule => rule.DefaultKey).HasMaxLength(100);
            // Nulls are distinct in PostgreSQL, so many rules can have no DefaultKey while a default pack rule stays unique.
            entity.HasIndex(rule => rule.DefaultKey).IsUnique();
            entity.HasIndex(rule => new { rule.Kind, rule.Position });
            entity.HasMany(rule => rule.Scope).WithOne().HasForeignKey(entry => entry.AlertRuleId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(rule => rule.DestinationMode).HasConversion<string>().HasMaxLength(20).HasDefaultValue(AlertDestinationMode.All);
            entity.Property(rule => rule.TicketMode).HasConversion<string>().HasMaxLength(20).HasDefaultValue(AlertTicketMode.FollowRules);
            entity.Property(rule => rule.TicketPsaMode).HasConversion<string>().HasMaxLength(20).HasDefaultValue(AlertTicketPsaMode.All);
            entity.Property(rule => rule.TicketTrigger).HasConversion<string>().HasMaxLength(20).HasDefaultValue(AlertTicketTrigger.Immediate);
            entity.HasMany(rule => rule.Destinations).WithOne().HasForeignKey(link => link.AlertRuleId).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(rule => rule.TicketPsas).WithOne().HasForeignKey(link => link.AlertRuleId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(rule => rule.QuietMode).HasConversion<string>().HasMaxLength(20).HasDefaultValue(AlertQuietMode.Off);
            entity.Property(rule => rule.QuietIgnoredForCritical).HasDefaultValue(true);
            entity.HasMany(rule => rule.EscalationDestinations).WithOne().HasForeignKey(link => link.AlertRuleId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AlertRuleEscalationDestination>(entity =>
        {
            entity.HasKey(link => new { link.AlertRuleId, link.AlertDestinationId });
            entity.HasOne<AlertDestination>().WithMany().HasForeignKey(link => link.AlertDestinationId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NotificationSettings>().Property(settings => settings.TimeZoneId).HasMaxLength(100).HasDefaultValue("UTC");

        modelBuilder.Entity<DotMarc.DnsPush.DnsPushBatch>(entity =>
        {
            entity.Property(batch => batch.StartedBy).HasMaxLength(UserDashboardPreference.MaxUserKeyLength);
            entity.Property(batch => batch.Provider).HasMaxLength(50);
            entity.Property(batch => batch.Target).HasMaxLength(50);
            entity.Property(batch => batch.Status).HasConversion<string>().HasMaxLength(20);
            entity.HasIndex(batch => batch.ExpiresUtc);
            entity.HasIndex(batch => new { batch.StartedBy, batch.ScopeGroupId, batch.CreatedUtc });
            entity.HasMany(batch => batch.Domains).WithOne().HasForeignKey(row => row.BatchId).OnDelete(DeleteBehavior.Cascade);
        });

        // No foreign key to Domains on purpose: a batch row keeps the domain's name and outlives the domain if it is deleted.
        modelBuilder.Entity<DotMarc.DnsPush.DnsPushBatchDomain>(entity =>
        {
            entity.Property(row => row.DomainName).HasMaxLength(253);
            entity.Property(row => row.Status).HasConversion<string>().HasMaxLength(30);
            entity.Property(row => row.PlanFingerprint).HasMaxLength(64);
            entity.Property(row => row.Detail).HasMaxLength(500);
            entity.HasIndex(row => new { row.BatchId, row.Position });
        });

        modelBuilder.Entity<AlertDestination>(entity =>
        {
            entity.Property(destination => destination.Name).HasMaxLength(100);
            entity.Property(destination => destination.Kind).HasConversion<string>().HasMaxLength(20);
            entity.Property(destination => destination.Url).HasMaxLength(2000);
            // Names are unique ignoring case. EF can't declare an index on lower("Name"), so the migration creates it in SQL.
        });

        modelBuilder.Entity<AlertRuleDestination>(entity =>
        {
            entity.HasKey(link => new { link.AlertRuleId, link.AlertDestinationId });
            entity.HasOne<AlertDestination>().WithMany().HasForeignKey(link => link.AlertDestinationId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AlertRulePsa>(entity =>
        {
            entity.HasKey(link => new { link.AlertRuleId, link.Psa });
            entity.Property(link => link.Psa).HasConversion<string>().HasMaxLength(20);
        });

        modelBuilder.Entity<AlertRuleScopeEntry>(entity =>
        {
            entity.Property(entry => entry.Target).HasConversion<string>().HasMaxLength(10);
            entity.HasIndex(entry => new { entry.AlertRuleId, entry.Target, entry.TargetId, entry.Exclude }).IsUnique();
        });

        modelBuilder.Entity<AlertTicketRule>(entity =>
        {
            entity.Property(rule => rule.AlertType).HasMaxLength(100);
            entity.HasOne<AlertRule>().WithMany(rule => rule.SharedTicketRules)
                .HasForeignKey(rule => rule.AlertRuleId).OnDelete(DeleteBehavior.Restrict);

            // Deleting a group deletes its overrides. The global rows have no group and are never touched.
            entity.HasOne<Group>().WithMany().HasForeignKey(rule => rule.GroupId).OnDelete(DeleteBehavior.Cascade);

            // In PostgreSQL nulls are distinct in a unique index, so "one row per type and group" needs two indexes:
            // one for the group overrides and one for the global rows.
            entity.HasIndex(rule => new { rule.AlertType, rule.GroupId })
                .IsUnique()
                .HasFilter("\"GroupId\" IS NOT NULL");
            entity.HasIndex(rule => rule.AlertType)
                .IsUnique()
                .HasDatabaseName("IX_AlertTicketRules_AlertType_Global")
                .HasFilter("\"GroupId\" IS NULL");
        });

        modelBuilder.Entity<AlertRule>().HasIndex(rule => new { rule.Id, rule.DefaultKey }).IsUnique();

        modelBuilder.Entity<DotMarc.Psa.PsaCompanyLink>(entity =>
        {
            entity.Property(link => link.Psa).HasConversion<string>().HasMaxLength(20);
            entity.Property(link => link.CompanyId).HasMaxLength(64);
            entity.Property(link => link.CompanyName).HasMaxLength(256);
            entity.HasOne<Group>().WithMany(group => group.PsaCompanyLinks).HasForeignKey(link => link.GroupId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Domain>().WithMany(domain => domain.PsaCompanyLinks).HasForeignKey(link => link.DomainId).OnDelete(DeleteBehavior.Cascade);

            // Nulls are distinct in a PostgreSQL unique index, so these allow any number of domain links per PSA in the
            // first and group links in the second, while keeping one link per PSA per owner.
            entity.HasIndex(link => new { link.Psa, link.GroupId }).IsUnique();
            entity.HasIndex(link => new { link.Psa, link.DomainId }).IsUnique();
            entity.ToTable(table => table.HasCheckConstraint("CK_PsaCompanyLinks_OneOwner", "(\"GroupId\" IS NULL) <> (\"DomainId\" IS NULL)"));
        });

        modelBuilder.Entity<DotMarc.Psa.AlertTicket>(entity =>
        {
            entity.Property(ticket => ticket.Psa).HasConversion<string>().HasMaxLength(20);
            entity.Property(ticket => ticket.TicketId).HasMaxLength(64);
            entity.HasOne<AlertEvent>().WithMany(alert => alert.Tickets).HasForeignKey(ticket => ticket.AlertEventId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(ticket => new { ticket.AlertEventId, ticket.Psa }).IsUnique();
            entity.HasIndex(ticket => new { ticket.Psa, ticket.TicketId });
        });

        modelBuilder.Entity<DomainAlertState>(entity =>
        {
            entity.Property(state => state.Item).HasMaxLength(40);
            entity.Property(state => state.Baseline).HasMaxLength(2000);
            entity.HasIndex(state => new { state.DomainId, state.Item }).IsUnique();
            entity.HasOne<Domain>().WithMany(domain => domain.AlertStates).HasForeignKey(state => state.DomainId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DomainDkimRecord>(entity =>
        {
            entity.Property(record => record.Selector).HasMaxLength(63);
            entity.Property(record => record.RecordType).HasConversion<string>().HasMaxLength(10);
            entity.Property(record => record.Value).HasMaxLength(4096);
            entity.HasIndex(record => new { record.DomainId, record.Selector }).IsUnique();
            entity.HasOne<Domain>().WithMany(domain => domain.DkimRecords).HasForeignKey(record => record.DomainId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DnsRecordSettings>(entity =>
        {
            entity.Property(settings => settings.SpfAllQualifier).HasConversion<string>().HasMaxLength(10);
            entity.Property(settings => settings.TargetDmarcPolicy).HasConversion<string>();
            entity.Property(settings => settings.TargetDmarcSubdomainPolicy).HasConversion<string>();
            entity.Property(settings => settings.AdditionalRuaAddress).HasMaxLength(DotMarc.Notifications.DnsRecordSettings.MaxAdditionalRuaAddressLength);
        });

        modelBuilder.Entity<EncryptedSecret>(entity =>
        {
            entity.HasKey(s => s.Key);
        });

        // Seeds the one row every reader relies on existing (see NotificationSettings's doc
        // comment) - HasData rather than runtime bootstrap logic (cf. AccessBootstrapper) because
        // there's no leader-election concern here: it's static seed data applied once by the
        // migration itself, not something computed per-deployment at startup.
        modelBuilder.Entity<NotificationSettings>().HasData(new NotificationSettings { Id = 1 });
        modelBuilder.Entity<AuditSettings>().HasData(new AuditSettings { Id = 1 });

        modelBuilder.Entity<AuditEntry>(entity =>
        {
            entity.Property(auditEntry => auditEntry.Kind).HasConversion<string>().HasMaxLength(16);
            entity.Property(auditEntry => auditEntry.ActorKind).HasConversion<string>().HasMaxLength(16);
            entity.Property(auditEntry => auditEntry.Action).HasMaxLength(64);
            entity.Property(auditEntry => auditEntry.TargetType).HasMaxLength(32);

            // Stored as jsonb through a converter, like Role.Permissions uses one for its list, so the column can be
            // queried in SQL later without a separate changes table.
            entity.Property(auditEntry => auditEntry.Changes)
                .HasColumnType("jsonb")
                .HasConversion(
                    changes => JsonSerializer.Serialize(changes, AuditJson.Options),
                    stored => JsonSerializer.Deserialize<List<AuditFieldChange>>(stored, AuditJson.Options) ?? new List<AuditFieldChange>())
                .Metadata.SetValueComparer(new ValueComparer<List<AuditFieldChange>>(
                    (left, right) => left!.SequenceEqual(right!),
                    changes => changes.Aggregate(0, (hash, change) => HashCode.Combine(hash, change.GetHashCode())),
                    changes => changes.ToList()));

            entity.HasIndex(auditEntry => auditEntry.OccurredUtc).IsDescending();
            entity.HasIndex(auditEntry => new { auditEntry.Kind, auditEntry.OccurredUtc });
            entity.HasIndex(auditEntry => auditEntry.ActorEmail);
            entity.HasIndex(auditEntry => new { auditEntry.TargetType, auditEntry.TargetId });
        });
        modelBuilder.Entity<HaloPsaSettings>().HasData(new HaloPsaSettings { Id = 1 });
        modelBuilder.Entity<DotMarc.Psa.ConnectWise.ConnectWiseSettings>().HasData(new DotMarc.Psa.ConnectWise.ConnectWiseSettings { Id = 1 });
        modelBuilder.Entity<DotMarc.Psa.Autotask.AutotaskSettings>().HasData(new DotMarc.Psa.Autotask.AutotaskSettings { Id = 1 });
        modelBuilder.Entity<DotMarc.Psa.NinjaOne.NinjaOneSettings>().HasData(new DotMarc.Psa.NinjaOne.NinjaOneSettings { Id = 1, NewStatusId = DotMarc.Psa.NinjaOne.NinjaOneOptions.NewStatusId, NewStatusName = "New" });
        modelBuilder.Entity<DotMarc.Psa.SuperOps.SuperOpsSettings>().HasData(new DotMarc.Psa.SuperOps.SuperOpsSettings { Id = 1 });
        modelBuilder.Entity<CloudflareDnsSettings>().HasData(new CloudflareDnsSettings { Id = 1 });
        modelBuilder.Entity<AzureDnsSettings>().HasData(new AzureDnsSettings { Id = 1 });
        modelBuilder.Entity<GoogleCloudDnsSettings>().HasData(new GoogleCloudDnsSettings { Id = 1 });
        modelBuilder.Entity<DnsRecordSettings>().HasData(new DnsRecordSettings { Id = 1 });

        modelBuilder.Entity<DotMarc.Portal.BrandingSettings>(entity =>
        {
            entity.Property(settings => settings.ProductName).HasMaxLength(60);
            entity.Property(settings => settings.PrimaryColour).HasMaxLength(7);
            entity.Property(settings => settings.SecondaryColour).HasMaxLength(7);
            entity.Property(settings => settings.DarkPrimaryColour).HasMaxLength(7);
            entity.Property(settings => settings.DarkSecondaryColour).HasMaxLength(7);
            entity.Property(settings => settings.LightBackgroundColour).HasMaxLength(7);
            entity.Property(settings => settings.LightSurfaceColour).HasMaxLength(7);
            entity.Property(settings => settings.DarkBackgroundColour).HasMaxLength(7);
            entity.Property(settings => settings.DarkSurfaceColour).HasMaxLength(7);
            entity.Property(settings => settings.SupportEmail).HasMaxLength(254);
            entity.Property(settings => settings.SupportUrl).HasMaxLength(500);
            entity.Property(settings => settings.SupportPhone).HasMaxLength(40);
            entity.Property(settings => settings.FooterText).HasMaxLength(200);
            entity.HasData(new DotMarc.Portal.BrandingSettings
            {
                Id = 1,
                ProductName = "dotMARC",
                PrimaryColour = DotMarc.Portal.BrandingSettings.DefaultPrimaryColour,
                SecondaryColour = DotMarc.Portal.BrandingSettings.DefaultSecondaryColour,
            });
        });
        modelBuilder.Entity<DotMarc.Portal.BrandingImage>(entity =>
        {
            entity.Property(image => image.Id).ValueGeneratedNever();
            entity.Property(image => image.ContentType).HasMaxLength(40);
            entity.Property(image => image.Sha256).HasMaxLength(64);
        });
        modelBuilder.Entity<DotMarc.Reporting.ClientReports.ReportSettings>(entity =>
        {
            entity.Property(settings => settings.TimeZoneId).HasMaxLength(64);
            entity.Property(settings => settings.NumberFormat).HasMaxLength(20).HasDefaultValue(DotMarc.Reporting.ClientReports.ReportSettings.DefaultNumberFormat);
            entity.HasData(new DotMarc.Reporting.ClientReports.ReportSettings { Id = 1 });
        });
        modelBuilder.Entity<DotMarc.Reporting.ClientReports.GroupReportSchedule>(entity =>
        {
            entity.HasKey(schedule => schedule.GroupId);
            entity.HasOne<Group>().WithOne().HasForeignKey<DotMarc.Reporting.ClientReports.GroupReportSchedule>(schedule => schedule.GroupId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(schedule => schedule.Frequency).HasConversion<string>().HasMaxLength(10);
        });
        modelBuilder.Entity<DotMarc.Reporting.ClientReports.ClientReportDelivery>(entity =>
        {
            entity.HasOne<Group>().WithMany().HasForeignKey(delivery => delivery.GroupId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(delivery => delivery.Kind).HasConversion<string>().HasMaxLength(10);
            entity.Property(delivery => delivery.Status).HasConversion<string>().HasMaxLength(10);
            entity.Property(delivery => delivery.RequestedBy).HasMaxLength(254);
            entity.Property(delivery => delivery.Error).HasMaxLength(1000);
            entity.HasIndex(delivery => new { delivery.GroupId, delivery.PeriodStart, delivery.PeriodEnd })
                .IsUnique()
                .HasFilter("\"Kind\" = 'Scheduled'");
        });
        modelBuilder.Entity<DotMarc.Email.EmailSettings>(entity =>
        {
            entity.Property(settings => settings.Provider).HasConversion<string>().HasMaxLength(10);
            entity.Property(settings => settings.SmtpSecurity).HasConversion<string>().HasMaxLength(15);
            entity.Property(settings => settings.FromAddress).HasMaxLength(254);
            entity.Property(settings => settings.FromName).HasMaxLength(100);
            entity.Property(settings => settings.SmtpHost).HasMaxLength(253);
            entity.Property(settings => settings.SmtpUsername).HasMaxLength(254);
            entity.HasData(new DotMarc.Email.EmailSettings { Id = 1 });
        });
        modelBuilder.Entity<DotMarc.Portal.GroupBranding>(entity =>
        {
            entity.HasKey(branding => branding.GroupId);
            entity.HasOne<Group>().WithOne().HasForeignKey<DotMarc.Portal.GroupBranding>(branding => branding.GroupId).OnDelete(DeleteBehavior.Cascade);
            entity.Property(branding => branding.DisplayName).HasMaxLength(100);
            entity.Property(branding => branding.PrimaryColour).HasMaxLength(7);
            entity.Property(branding => branding.SecondaryColour).HasMaxLength(7);
            entity.Property(branding => branding.DarkPrimaryColour).HasMaxLength(7);
            entity.Property(branding => branding.DarkSecondaryColour).HasMaxLength(7);
        });
    }
}
