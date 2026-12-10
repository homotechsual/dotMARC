using System.Security.Claims;
using DotMarc.Audit;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Security;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace DotMarc.Tests.Baselines;

[Collection("Postgres")]
public sealed class DomainBaselineServiceTests(PostgresContainerFixture fixture)
{
    private static DotMarcDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connection).Options);

    private static async Task<int> SaveReviewedAsync(DotMarcDbContext db, ClaimsPrincipal user,
        Microsoft.AspNetCore.Authorization.IAuthorizationService authorization, AuditActor actor, int? id, DomainBaselineInput input)
    {
        var baseline = id is null ? null : await db.DomainBaselines.AsNoTracking().SingleAsync(b => b.Id == id);
        var domains = id is null ? [] : await db.Domains.AsNoTracking().WithBaselineExpectations()
            .Where(d => d.DomainBaselineId == id || d.Groups.Any(g => g.DomainBaselineId == id)).ToListAsync();
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync();
        return await DomainBaselineService.SaveAsync(db, user, authorization, actor, id, input,
            preview: DomainBaselineReview.Definition(baseline, input, domains, settings));
    }

    private static async Task SetGroupReviewedAsync(DotMarcDbContext db, ClaimsPrincipal user,
        Microsoft.AspNetCore.Authorization.IAuthorizationService authorization, AuditActor actor, int groupId, int? baselineId)
    {
        var group = await db.Groups.AsNoTracking().Include(g => g.DomainBaseline).SingleAsync(g => g.Id == groupId);
        var domains = await db.Domains.AsNoTracking().WithBaselineExpectations().Where(d => d.Groups.Any(g => g.Id == groupId)).ToListAsync();
        var baseline = baselineId is null ? null : await db.DomainBaselines.AsNoTracking().SingleAsync(b => b.Id == baselineId);
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync();
        await DomainBaselineAssignmentService.SetGroupAsync(db, user, authorization, actor, groupId, baselineId,
            preview: DomainBaselineReview.GroupAssignment(group, domains, baseline, settings));
    }

    private static async Task SetDomainReviewedAsync(DotMarcDbContext db, ClaimsPrincipal user,
        Microsoft.AspNetCore.Authorization.IAuthorizationService authorization, AuditActor actor, int domainId, int? baselineId,
        DomainBaselineOverrides overrides)
    {
        var domain = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Id == domainId);
        var baseline = baselineId is null ? null : await db.DomainBaselines.AsNoTracking().SingleAsync(b => b.Id == baselineId);
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync();
        await DomainBaselineAssignmentService.SetDomainAsync(db, user, authorization, actor, domainId, baselineId, overrides,
            preview: DomainBaselineReview.Assignment(domain, baseline, overrides, settings));
    }

    [Fact]
    public async Task FreshInstallSeedsParkedAsANonMailBaseline()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var definitions = await db.DomainBaselines.AsNoTracking().ToListAsync();
            Assert.All(definitions, b => { Assert.True(b.RequireDmarcReporting); Assert.False(b.NeedsRecommendationReview); });
            var parked = await db.DomainBaselines.SingleAsync(b => b.SystemIntentProfile == DomainIntentProfile.Parked);
            Assert.True(parked.SendingProhibited);
            Assert.True(parked.ReceivingProhibited);
            Assert.True(parked.RequireDmarcReporting);
            Assert.False(parked.ExpectRegularReports);
            Assert.Equal(DmarcPolicyLevel.Reject, parked.TargetDmarcPolicy);
            Assert.Null(parked.TargetDmarcSubdomainPolicy);

            var domain = new Domain { Name = "parked.test", IsMonitored = true, DomainBaseline = parked };
            var effective = DomainBaselineResolver.Resolve(domain);
            Assert.True(effective.SendingProhibited.Value);
            Assert.True(effective.ReceivingProhibited.Value);
            Assert.True(effective.RequireDmarcReporting.Value);
            Assert.False(DomainBaselineResolver.OperationalExpectRegularReports(domain));
            var target = DmarcTargetResolver.Resolve(domain, new DnsRecordSettings());
            Assert.Equal(DmarcPolicyLevel.Reject, target!.Policy);
            Assert.Equal(DmarcPolicyLevel.Reject, target.SubdomainPolicy);
        }
    }

    [Fact]
    public async Task UpgradeWithOnlyAGroupDoesNotChangeParkedExpectations()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using (var before = Context(connection))
            {
                await before.GetService<IMigrator>().MigrateAsync("20261204175102_UseDerivedTagMembership");
                await before.Database.ExecuteSqlRawAsync("""INSERT INTO "Groups" ("Name", "IntentProfile") VALUES ('Old group', 'Parked')""");
            }
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var parked = await db.DomainBaselines.SingleAsync(b => b.SystemIntentProfile == DomainIntentProfile.Parked);
            Assert.Null(parked.SendingProhibited);
            Assert.Null(parked.ReceivingProhibited);
            Assert.Null(parked.RequireDmarcReporting);
            Assert.Null(parked.TargetDmarcPolicy);
            Assert.False(parked.ExpectRegularReports);
            Assert.True(parked.NeedsRecommendationReview);
            Assert.Equal(parked.Id, (await db.Groups.SingleAsync()).DomainBaselineId);
        }
    }

    [Fact]
    public async Task UpgradeAfterBaselinesExistPreservesCustomisedParkedDefinition()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using (var before = Context(connection))
            {
                await before.GetService<IMigrator>().MigrateAsync("20261204214721_AssignDomainBaselineDefinitions");
                await before.Database.ExecuteSqlRawAsync("""
                    UPDATE "DomainBaselines" SET "Name" = 'Custom parked', "SendingProhibited" = FALSE,
                        "ReceivingProhibited" = NULL, "RequireDmarcReporting" = FALSE, "TargetDmarcPolicy" = 'Quarantine'
                    WHERE "SystemIntentProfile" = 'Parked'
                    """);
            }
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var parked = await db.DomainBaselines.SingleAsync(b => b.SystemIntentProfile == DomainIntentProfile.Parked);
            Assert.Equal("Custom parked", parked.Name);
            Assert.False(parked.SendingProhibited);
            Assert.Null(parked.ReceivingProhibited);
            Assert.False(parked.RequireDmarcReporting);
            Assert.Equal(DmarcPolicyLevel.Quarantine, parked.TargetDmarcPolicy);
            Assert.True(parked.NeedsRecommendationReview);
        }
    }

    [Fact]
    public async Task UpgradePromptsForChangedRecommendationsAndRecordsKeepOrApplyDecisions()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using (var before = Context(connection))
            {
                await before.GetService<IMigrator>().MigrateAsync("20261204224424_AddDnsCheckFailureTimes");
                await before.Database.ExecuteSqlRawAsync("""
                    UPDATE "DomainBaselines" SET "RequireDmarcReporting" = NULL WHERE "SystemIntentProfile" = 'Active';
                    UPDATE "DomainBaselines" SET "RequireDmarcReporting" = FALSE WHERE "SystemIntentProfile" = 'Alias';
                    UPDATE "DomainBaselines" SET "SendingProhibited" = NULL, "ReceivingProhibited" = NULL,
                        "RequireDmarcReporting" = NULL, "TargetDmarcPolicy" = NULL WHERE "SystemIntentProfile" = 'Parked';
                    """);
            }
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var presets = await db.DomainBaselines.AsNoTracking().ToListAsync();
            Assert.All(presets, b => Assert.True(b.NeedsRecommendationReview));
            var active = presets.Single(b => b.SystemIntentProfile == DomainIntentProfile.Active);
            var alias = presets.Single(b => b.SystemIntentProfile == DomainIntentProfile.Alias);
            Assert.Null(active.RequireDmarcReporting);
            Assert.False(alias.RequireDmarcReporting);

            var group = new Group { Name = "Optional reports", DomainBaseline = new DomainBaseline { Name = "Optional", RequireDmarcReporting = false } };
            db.Domains.AddRange(
                new Domain { Name = "alias.test", DomainBaselineId = alias.Id, Groups = [group] },
                new Domain { Name = "override.test", DomainBaselineId = alias.Id, RequireDmarcReportingOverride = false });
            await db.SaveChangesAsync();
            var aliasDomain = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Name == "alias.test");
            var replacement = new DomainBaseline { Id = alias.Id, Name = alias.Name, RequireDmarcReporting = true };
            var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync();
            var impact = DomainBaselineChangePreview.ForDefinition(aliasDomain, replacement, settings);
            Assert.False(impact.Before.RequireDmarcReporting.Value);
            Assert.True(impact.After.RequireDmarcReporting.Value);

            var user = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
            var allowed = new PolicyNamedAuthorizationService(nameof(Permission.BaselinesManage));
            var denied = new PolicyNamedAuthorizationService();
            var keep = new DomainBaselineInput(active.Name, active.SendingProhibited, active.ReceivingProhibited,
                active.RequireDmarcReporting, active.ExpectRegularReports, active.TargetDmarcPolicy, active.TargetDmarcSubdomainPolicy);
            var oldPreview = DomainBaselineReview.Definition(active, keep, [], settings);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SaveReviewedAsync(db, user, denied, TestActors.Admin, active.Id, keep));
            Assert.True((await db.DomainBaselines.AsNoTracking().SingleAsync(b => b.Id == active.Id)).NeedsRecommendationReview);
            await SaveReviewedAsync(db, user, allowed, TestActors.Admin, active.Id, keep);
            await Assert.ThrowsAsync<StaleBaselinePreviewException>(() =>
                DomainBaselineService.SaveAsync(db, user, allowed, TestActors.Admin, active.Id, keep, preview: oldPreview));
            await SaveReviewedAsync(db, user, allowed, TestActors.Admin, alias.Id,
                new(alias.Name, alias.SendingProhibited, alias.ReceivingProhibited, true, alias.ExpectRegularReports,
                    alias.TargetDmarcPolicy, alias.TargetDmarcSubdomainPolicy));
            var current = await db.DomainBaselines.AsNoTracking().ToListAsync();
            Assert.False(current.Single(b => b.Id == active.Id).NeedsRecommendationReview);
            Assert.Null(current.Single(b => b.Id == active.Id).RequireDmarcReporting);
            Assert.False(current.Single(b => b.Id == alias.Id).NeedsRecommendationReview);
            Assert.True(current.Single(b => b.Id == alias.Id).RequireDmarcReporting);
            var updatedAlias = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Name == "alias.test");
            var exception = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Name == "override.test");
            Assert.True(DomainBaselineResolver.OperationalReportingDestination(updatedAlias));
            Assert.False(DomainBaselineResolver.OperationalReportingDestination(exception));
            Assert.True(current.Single(b => b.SystemIntentProfile == DomainIntentProfile.Parked).NeedsRecommendationReview);
            Assert.Equal(2, await db.AuditEntries.CountAsync(a => a.Action == AuditActions.DomainBaselineSaved));
        }
    }

    [Fact]
    public async Task UpgradeSeedsDefinitionsWithoutChangingExistingAssignments()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using (var before = Context(connection))
            {
                await before.GetService<IMigrator>().MigrateAsync("20261204175102_UseDerivedTagMembership");
                await before.Database.ExecuteSqlRawAsync("""
                    INSERT INTO "Domains" (
                        "Name", "IsMonitored", "IntentProfile", "SendingProhibited", "SortOrder", "FirstSeenUtc", "DmarcCheckStatus",
                        "DkimCheckStatus", "DkimSelectors", "DmarcAuthorizationCheckStatus", "DnsProvider", "DnsNameservers",
                        "MtaStsEnabled", "MtaStsMaxAgeSeconds", "MtaStsMode", "MtaStsMxHosts", "MtaStsStatus",
                        "MxCheckStatus", "SpfCheckStatus", "TlsrptCheckStatus")
                    VALUES ('old.example', true, 'Parked', true, 0, '2026-11-01T00:00:00Z', 'Ok',
                        'Ok', ARRAY[]::text[], 'Ok', 'Unknown', ARRAY[]::text[],
                        false, 604800, 'Testing', ARRAY[]::text[], 'NotConfigured', 'Ok', 'NullSpf', 'Ok');
                    INSERT INTO "Groups" ("Name", "IntentProfile") VALUES ('Old group', 'Active');
                    INSERT INTO "DomainGroup" ("DomainsId", "GroupsId")
                    SELECT d."Id", g."Id" FROM "Domains" d CROSS JOIN "Groups" g
                    WHERE d."Name" = 'old.example' AND g."Name" = 'Old group';
                    """);
            }
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var presets = await db.DomainBaselines.OrderBy(b => b.Name).ToListAsync();
            Assert.Equal(["Active", "Alias", "Parked"], presets.Select(b => b.Name));
            Assert.All(presets, b => { Assert.Null(b.SendingProhibited); Assert.Null(b.ReceivingProhibited); });
            Assert.True(presets.Single(b => b.Name == "Active").ExpectRegularReports);
            Assert.False(presets.Single(b => b.Name == "Alias").ExpectRegularReports);
            var parked = presets.Single(b => b.Name == "Parked");
            Assert.Null(parked.RequireDmarcReporting);
            Assert.Null(parked.TargetDmarcPolicy);
            Assert.All(presets, b => Assert.True(b.NeedsRecommendationReview));
            var domain = await db.Domains.WithBaselineExpectations().SingleAsync();
            Assert.Equal(DomainIntentProfile.Parked, domain.IntentProfile);
            Assert.True(domain.SendingProhibited);
            Assert.True(domain.SendingProhibitedOverride);
            Assert.NotNull(domain.DomainBaselineId);
            Assert.Equal(DomainIntentProfile.Active, Assert.Single(domain.Groups).DomainBaseline!.SystemIntentProfile);
            Assert.False(DomainBaselineResolver.OperationalExpectRegularReports(domain));
            Assert.False(DomainIntentProfileResolver.Resolve(domain).ExpectRegularReports);

            var proposal = new DomainBaseline
            {
                Id = parked.Id, Name = parked.Name, SendingProhibited = true, ReceivingProhibited = true,
                RequireDmarcReporting = true, ExpectRegularReports = false, TargetDmarcPolicy = DmarcPolicyLevel.Reject
            };
            var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync();
            var impact = DomainBaselineChangePreview.ForDefinition(domain, proposal, settings);
            Assert.False(impact.Before.ReceivingProhibited.Value);
            Assert.True(impact.After.ReceivingProhibited.Value);
            Assert.Equal(DmarcPolicyLevel.Reject, impact.TargetAfter!.Policy);
            db.Domains.Add(new Domain
            {
                Name = "exception.example", DomainBaselineId = parked.Id,
                ReceivingProhibitedOverride = false, TargetDmarcPolicy = DmarcPolicyLevel.None
            });
            await db.SaveChangesAsync();
            var input = new DomainBaselineInput(parked.Name, true, true, true, false, DmarcPolicyLevel.Reject, null);
            await SaveReviewedAsync(db, new ClaimsPrincipal(new ClaimsIdentity([], "test")),
                new PolicyNamedAuthorizationService(nameof(Permission.BaselinesManage)), TestActors.Admin, parked.Id, input);
            var updated = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Name == "old.example");
            Assert.False((await db.DomainBaselines.AsNoTracking().SingleAsync(b => b.Id == parked.Id)).NeedsRecommendationReview);
            Assert.True(DomainBaselineResolver.OperationalSending(updated));
            Assert.True(DomainBaselineResolver.OperationalReceiving(updated));
            Assert.True(DomainBaselineResolver.OperationalReportingDestination(updated));
            Assert.False(DomainBaselineResolver.OperationalExpectRegularReports(updated));
            Assert.Equal(DmarcPolicyLevel.Reject, DmarcTargetResolver.Resolve(updated, settings)!.Policy);
            var exception = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Name == "exception.example");
            Assert.False(DomainBaselineResolver.OperationalReceiving(exception));
            Assert.Equal(DmarcPolicyLevel.None, DmarcTargetResolver.Resolve(exception, settings)!.Policy);
        }
    }

    [Fact]
    public async Task DefinitionsRequireUnrestrictedPermissionAndAreAudited()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var allowed = new PolicyNamedAuthorizationService(nameof(Permission.BaselinesManage));
            var denied = new PolicyNamedAuthorizationService();
            var user = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
            var scoped = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(UserAccessClaimsTransformation.ScopedGroupClaimType, "1")], "test"));
            var input = new DomainBaselineInput("Example", true, null, null, false, null, null);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SaveReviewedAsync(db, user, denied, TestActors.Admin, null, input));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SaveReviewedAsync(db, scoped, allowed, TestActors.Admin, null, input));
            var id = await SaveReviewedAsync(db, user, allowed, TestActors.Admin, null, input);
            await SaveReviewedAsync(db, user, allowed, TestActors.Admin, id, input);
            await SaveReviewedAsync(db, user, allowed, TestActors.Admin, id, input with { SendingProhibited = false });
            Assert.False((await db.DomainBaselines.FindAsync(id))!.SendingProhibited);
            Assert.Equal(2, await db.AuditEntries.CountAsync(a => a.Action == AuditActions.DomainBaselineSaved));
        }
    }

    [Fact]
    public async Task AssignmentsInheritFieldwiseAndInvalidateChecksOnChange()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
            var authorization = new PolicyNamedAuthorizationService(nameof(Permission.BaselinesManage));
            int domainId, firstId, secondId, baselineId, conflictId;
            await using (var db = Context(connection))
            {
                await db.Database.MigrateAsync();
                var first = new Group { Name = "First" };
                var second = new Group { Name = "Second" };
                var domain = new Domain { Name = "example.test", IsMonitored = true, Groups = [first, second],
                    DkimCheckStatus = DkimCheckStatus.Ok, DmarcCheckStatus = DmarcCheckStatus.Ok,
                    DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.Ok };
                var baseline = new DomainBaseline { Name = "No send", SendingProhibited = true, RequireDmarcReporting = false };
                var conflict = new DomainBaseline { Name = "Sending", SendingProhibited = false };
                db.AddRange(domain, baseline, conflict);
                await db.SaveChangesAsync();
                (domainId, firstId, secondId, baselineId, conflictId) = (domain.Id, first.Id, second.Id, baseline.Id, conflict.Id);
            }
            await using (var db = Context(connection))
            {
                await SetGroupReviewedAsync(db, user, authorization, TestActors.Admin, firstId, baselineId);
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.Include(d => d.DomainBaseline).Include(d => d.Groups).ThenInclude(g => g.DomainBaseline).SingleAsync();
                Assert.True(DomainBaselineResolver.OperationalSending(domain));
                Assert.False(DomainBaselineResolver.OperationalReportingDestination(domain));
                Assert.Equal(DkimCheckStatus.NotConfigured, domain.DkimCheckStatus);
                Assert.Equal(DmarcCheckStatus.NotChecked, domain.DmarcCheckStatus);
                Assert.Equal(DmarcAuthorizationCheckStatus.NotChecked, domain.DmarcAuthorizationCheckStatus);
                await SetGroupReviewedAsync(db, user, authorization, TestActors.Admin, secondId, conflictId);
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.Include(d => d.DomainBaseline).Include(d => d.Groups).ThenInclude(g => g.DomainBaseline).SingleAsync();
                var result = DomainBaselineResolver.Resolve(domain);
                Assert.True(result.SendingProhibited.Conflict);
                Assert.Null(result.SendingProhibited.Value);
                Assert.False(DomainBaselineResolver.OperationalSending(domain));
                Assert.False(result.RequireDmarcReporting.Value);
                await SetDomainReviewedAsync(db, user, authorization, TestActors.Admin, domainId, null, new(true, null, null, null));
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.Include(d => d.DomainBaseline).Include(d => d.Groups).ThenInclude(g => g.DomainBaseline).SingleAsync();
                Assert.True(DomainBaselineResolver.OperationalSending(domain));
                Assert.Equal("Domain override", DomainBaselineResolver.Resolve(domain).SendingProhibited.Source);
                await SetDomainReviewedAsync(db, user, authorization, TestActors.Admin, domainId, null, new(null, null, null, null));
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.Include(d => d.DomainBaseline).Include(d => d.Groups).ThenInclude(g => g.DomainBaseline).SingleAsync();
                Assert.True(DomainBaselineResolver.Resolve(domain).SendingProhibited.Conflict);
            }
        }
    }

    [Fact]
    public async Task BuiltInAndCustomAssignmentsPreserveDerivedTagIdentity()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
            var authorization = new PolicyNamedAuthorizationService(nameof(Permission.BaselinesManage));
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var group = new Group { Name = "Group" };
            var domain = new Domain { Name = "example.test", Groups = [group] };
            var custom = new DomainBaseline { Name = "Custom" };
            db.AddRange(domain, custom);
            await db.SaveChangesAsync();
            var activeId = await db.DomainBaselines.Where(b => b.SystemIntentProfile == DomainIntentProfile.Active).Select(b => b.Id).SingleAsync();
            await SetGroupReviewedAsync(db, user, authorization, TestActors.Admin, group.Id, activeId);
            Assert.Contains(await db.Domains.AsNoTracking().Where(d => d.Id == domain.Id).SelectMany(d => d.Tags).ToListAsync(),
                t => t.SystemIntentProfile == DomainIntentProfile.Active);
            await SetDomainReviewedAsync(db, user, authorization, TestActors.Admin, domain.Id, custom.Id, new(null, null, null, null));
            Assert.DoesNotContain(await db.Domains.AsNoTracking().Where(d => d.Id == domain.Id).SelectMany(d => d.Tags).ToListAsync(),
                t => t.SystemIntentProfile is not null);
            await SetDomainReviewedAsync(db, user, authorization, TestActors.Admin, domain.Id, null, new(null, null, null, null));
            Assert.Contains(await db.Domains.AsNoTracking().Where(d => d.Id == domain.Id).SelectMany(d => d.Tags).ToListAsync(),
                t => t.SystemIntentProfile == DomainIntentProfile.Active);
            var other = new Group { Name = "Other", DomainBaselineId = custom.Id };
            db.Groups.Add(other);
            await db.SaveChangesAsync();
            await GroupManagementService.SetDomainGroupsAsync(db, TestActors.Admin, domain.Id, [group.Id, other.Id]);
            var loaded = await db.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Id == domain.Id);
            Assert.True(DomainIntentProfileResolver.Resolve(loaded).Conflict);
            Assert.DoesNotContain(await db.Domains.AsNoTracking().Where(d => d.Id == domain.Id).SelectMany(d => d.Tags).ToListAsync(),
                t => t.SystemIntentProfile is not null);
        }
    }

    [Fact]
    public async Task MembershipAndDefinitionChangesInvalidateRelevantDnsChecks()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            var user = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
            var authorization = new PolicyNamedAuthorizationService(nameof(Permission.BaselinesManage));
            int domainId, groupId, baselineId;
            await using (var db = Context(connection))
            {
                await db.Database.MigrateAsync();
                var baseline = new DomainBaseline { Name = "Special", SendingProhibited = true, RequireDmarcReporting = false };
                var group = new Group { Name = "Client", DomainBaseline = baseline };
                var domain = new Domain { Name = "example.test", DkimCheckStatus = DkimCheckStatus.Ok,
                    DmarcCheckStatus = DmarcCheckStatus.Ok, DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.Ok };
                db.AddRange(domain, group);
                await db.SaveChangesAsync();
                (domainId, groupId, baselineId) = (domain.Id, group.Id, baseline.Id);
                await GroupManagementService.SetDomainGroupsAsync(db, TestActors.Admin, domainId, [groupId]);
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.SingleAsync();
                Assert.Equal(DkimCheckStatus.NotConfigured, domain.DkimCheckStatus);
                Assert.Equal(DmarcCheckStatus.NotChecked, domain.DmarcCheckStatus);
                domain.DkimCheckStatus = DkimCheckStatus.Ok;
                domain.DmarcCheckStatus = DmarcCheckStatus.Ok;
                await db.SaveChangesAsync();
                await SaveReviewedAsync(db, user, authorization, TestActors.Admin, baselineId,
                    new("Special", false, null, true, null, null, null));
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.SingleAsync();
                Assert.Equal(DkimCheckStatus.NotConfigured, domain.DkimCheckStatus);
                Assert.Equal(DmarcCheckStatus.NotChecked, domain.DmarcCheckStatus);
                domain.DkimCheckStatus = DkimCheckStatus.Ok;
                domain.DmarcCheckStatus = DmarcCheckStatus.Ok;
                await db.SaveChangesAsync();
                await SaveReviewedAsync(db, user, authorization, TestActors.Admin, baselineId,
                    new("Special", true, null, false, null, null, null));
                domain = await db.Domains.SingleAsync();
                domain.DkimCheckStatus = DkimCheckStatus.Ok;
                domain.DmarcCheckStatus = DmarcCheckStatus.Ok;
                await db.SaveChangesAsync();
                await GroupManagementService.RemoveGroupAsync(db, TestActors.Admin, groupId);
            }
            await using (var db = Context(connection))
            {
                var domain = await db.Domains.SingleAsync();
                Assert.Equal(DkimCheckStatus.NotConfigured, domain.DkimCheckStatus);
                Assert.Equal(DmarcCheckStatus.NotChecked, domain.DmarcCheckStatus);
            }
        }
    }

    [Fact]
    public async Task MailEditorWritesAndClearsOverridesWithoutChangingOtherInheritedFields()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var baseline = new DomainBaseline { Name = "Special", SendingProhibited = true, ReceivingProhibited = true };
            var domain = new Domain { Name = "example.test", DomainBaseline = baseline, IsMonitored = true };
            db.Domains.Add(domain);
            await db.SaveChangesAsync();
            await DomainManagementService.SetMailExpectationsAsync(db, TestActors.Admin, domain.Id, false, false, true, true,
                updateSendingOverride: true, updateReceivingOverride: false, updateReportingOverride: false);
            Assert.False(domain.SendingProhibitedOverride);
            Assert.Null(domain.ReceivingProhibitedOverride);
            Assert.True(DomainBaselineResolver.OperationalReceiving(domain));
            await DomainManagementService.SetMailExpectationsAsync(db, TestActors.Admin, domain.Id, false, false, true, true,
                updateSendingOverride: true, updateReceivingOverride: false, updateReportingOverride: false,
                useNullableOverrides: true, sendingOverride: null);
            Assert.Null(domain.SendingProhibitedOverride);
            Assert.True(DomainBaselineResolver.OperationalSending(domain));
            await using var reloaded = Context(connection);
            var stored = await reloaded.Domains.WithBaselineExpectations().SingleAsync();
            Assert.Null(stored.SendingProhibitedOverride);
            Assert.True(DomainBaselineResolver.OperationalSending(stored));
        }
    }

    [Fact]
    public async Task AssignmentsRejectMissingPermissionAndOutOfScopeDomain()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using var db = Context(connection);
            await db.Database.MigrateAsync();
            var group = new Group { Name = "Client" };
            var domain = new Domain { Name = "example.test", Groups = [group] };
            db.Domains.Add(domain);
            await db.SaveChangesAsync();
            var baselineId = await db.DomainBaselines.Where(b => b.SystemIntentProfile == DomainIntentProfile.Active).Select(b => b.Id).SingleAsync();
            var permitted = new PolicyNamedAuthorizationService(nameof(Permission.BaselinesManage));
            var denied = new PolicyNamedAuthorizationService();
            var unscoped = new ClaimsPrincipal(new ClaimsIdentity([], "test"));
            var scoped = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(UserAccessClaimsTransformation.ScopedGroupClaimType, (group.Id + 1).ToString())], "test"));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SetGroupReviewedAsync(db, unscoped, denied, TestActors.Admin, group.Id, baselineId));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                SetDomainReviewedAsync(db, scoped, permitted, TestActors.Admin, domain.Id, baselineId, new(null, null, null, null)));
            Assert.Null(domain.DomainBaselineId);
            Assert.Null(group.DomainBaselineId);
        }
    }
}
