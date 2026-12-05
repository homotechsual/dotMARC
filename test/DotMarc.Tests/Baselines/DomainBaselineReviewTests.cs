using System.Security.Claims;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Components.Dialogs;
using DotMarc.Tests.Internal;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace DotMarc.Tests.Baselines;

[Collection("Postgres")]
public sealed class DomainBaselineReviewTests(PostgresContainerFixture fixture)
{
    private static DotMarcDbContext Context(string connection) =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connection).Options);
    private static ClaimsPrincipal User() => new(new ClaimsIdentity([], "test"));
    private static PolicyNamedAuthorizationService Authorization() => new(nameof(Permission.BaselinesManage));

    [Fact]
    public async Task DomainReviewRejectsChangedOverridesAndSelectedDefinition()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            int domainId, baselineId;
            await using (var seed = Context(connection))
            {
                await seed.Database.MigrateAsync();
                var domain = new Domain { Name = "example.test", IsMonitored = true };
                var baseline = new DomainBaseline { Name = "Choice", SendingProhibited = true };
                seed.AddRange(domain, baseline);
                await seed.SaveChangesAsync();
                (domainId, baselineId) = (domain.Id, baseline.Id);
            }
            await using var reviewDb = Context(connection);
            var reviewed = await reviewDb.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync();
            var selected = await reviewDb.DomainBaselines.AsNoTracking().SingleAsync(b => b.Id == baselineId);
            var settings = await reviewDb.DnsRecordSettings.AsNoTracking().SingleAsync();
            var overrides = new DomainBaselineOverrides(null, null, null, null);
            var token = DomainBaselineReview.Assignment(reviewed, selected, overrides, settings);
            await using (var other = Context(connection))
            {
                var changed = await other.Domains.SingleAsync();
                changed.ReceivingProhibitedOverride = true;
                await other.SaveChangesAsync();
            }
            await using (var save = Context(connection))
                await Assert.ThrowsAsync<StaleBaselinePreviewException>(() =>
                    DomainBaselineAssignmentService.SetDomainAsync(save, User(), Authorization(), TestActors.Admin, domainId, baselineId, overrides, preview: token));
            await using (var other = Context(connection))
            {
                var changed = await other.DomainBaselines.SingleAsync(b => b.Id == baselineId);
                changed.SendingProhibited = false;
                await other.SaveChangesAsync();
            }
            await using var verify = Context(connection);
            var current = await verify.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync();
            var changedToken = DomainBaselineReview.Assignment(current, selected, overrides, settings);
            await Assert.ThrowsAsync<StaleBaselinePreviewException>(() =>
                DomainBaselineAssignmentService.SetDomainAsync(verify, User(), Authorization(), TestActors.Admin, domainId, baselineId, overrides, preview: changedToken));
            Assert.Null((await verify.Domains.AsNoTracking().SingleAsync()).DomainBaselineId);
        }
    }

    [Fact]
    public async Task GroupAndDefinitionReviewsRejectMembershipChanges()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            int groupId, baselineId;
            await using (var seed = Context(connection))
            {
                await seed.Database.MigrateAsync();
                var baseline = new DomainBaseline { Name = "Choice", SendingProhibited = true };
                var group = new Group { Name = "Client", DomainBaseline = baseline };
                seed.Domains.Add(new Domain { Name = "one.test", Groups = [group] });
                await seed.SaveChangesAsync();
                (groupId, baselineId) = (group.Id, baseline.Id);
            }
            await using var read = Context(connection);
            var groupSnapshot = await read.Groups.AsNoTracking().Include(g => g.DomainBaseline).SingleAsync();
            var domains = await read.Domains.AsNoTracking().WithBaselineExpectations().ToListAsync();
            var baselineSnapshot = groupSnapshot.DomainBaseline!;
            var settings = await read.DnsRecordSettings.AsNoTracking().SingleAsync();
            var groupToken = DomainBaselineReview.GroupAssignment(groupSnapshot, domains, null, settings);
            var input = new DomainBaselineInput("Choice", false, null, null, null, null, null);
            var definitionToken = DomainBaselineReview.Definition(baselineSnapshot, input, domains, settings);
            await using (var other = Context(connection))
            {
                var group = await other.Groups.SingleAsync();
                other.Domains.Add(new Domain { Name = "two.test", Groups = [group] });
                await other.SaveChangesAsync();
            }
            await using (var save = Context(connection))
                await Assert.ThrowsAsync<StaleBaselinePreviewException>(() =>
                    DomainBaselineAssignmentService.SetGroupAsync(save, User(), Authorization(), TestActors.Admin, groupId, null, preview: groupToken));
            await using (var save = Context(connection))
                await Assert.ThrowsAsync<StaleBaselinePreviewException>(() =>
                    DomainBaselineService.SaveAsync(save, User(), Authorization(), TestActors.Admin, baselineId, input, preview: definitionToken));
            await using var verify = Context(connection);
            Assert.True((await verify.DomainBaselines.SingleAsync(b => b.Id == baselineId)).SendingProhibited);
            Assert.Equal(baselineId, (await verify.Groups.SingleAsync()).DomainBaselineId);
        }
    }

    [Fact]
    public async Task TransactionLocksPreventWritesBetweenValidationAndSave()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using (var seed = Context(connection))
            {
                await seed.Database.MigrateAsync();
                seed.Domains.Add(new Domain { Name = "lock.test" });
                await seed.SaveChangesAsync();
            }
            await using var holder = Context(connection);
            await using var transaction = await DomainBaselineReview.LockAsync(holder, CancellationToken.None);
            await using var writer = Context(connection);
            var write = writer.Database.ExecuteSqlRawAsync("""UPDATE "Domains" SET "SendingProhibited" = true WHERE "Name" = 'lock.test'""");
            await Task.Delay(250);
            Assert.False(write.IsCompleted);
            await transaction.CommitAsync();
            await write;
        }
    }

    [Theory]
    [InlineData(BulkDomainAction.SetBaseline, true)]
    [InlineData(BulkDomainAction.SetBaselineOverride, true)]
    [InlineData(BulkDomainAction.SetTarget, false)]
    public void BaselinePickerIsIndependentOfTargetAction(BulkDomainAction action, bool shown) =>
        Assert.Equal(shown, BulkDomainActionService.NeedsBaselinePreview(action));

    [Theory]
    [InlineData(BulkDomainAction.SetBaseline, true)]
    [InlineData(BulkDomainAction.SetBaselineOverride, true)]
    [InlineData(BulkDomainAction.SetTarget, false)]
    public void BulkDialogRendersBaselinePreviewPickerForTheActualAction(BulkDomainAction action, bool expected)
    {
        var dialog = new BulkDomainActionDialog();
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(BulkDomainActionDialog).GetField("_loaded", flags)!.SetValue(dialog, true);
        typeof(BulkDomainActionDialog).GetField("_action", flags)!.SetValue(dialog, action);
        using var builder = new RenderTreeBuilder();
        typeof(BulkDomainActionDialog).GetMethod("BuildRenderTree", flags)!.Invoke(dialog, [builder]);
        var text = RenderedText(builder);
        Assert.Equal(expected, text.Contains("and preview impact", StringComparison.Ordinal));
    }

    [Fact]
    public void BulkExpectationChoicesExplainWhatYesAndNoMean()
    {
        var dialog = new DomainBaselineAssignmentDialog();
        typeof(DomainBaselineAssignmentDialog).GetProperty(nameof(DomainBaselineAssignmentDialog.IsBulkOverride))!.SetValue(dialog, true);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        using var builder = new RenderTreeBuilder();
        typeof(DomainBaselineAssignmentDialog).GetMethod("BuildRenderTree", flags)!.Invoke(dialog, [builder]);
        var text = RenderedText(builder);
        Assert.Contains("Sending prohibited", text);
        Assert.Contains("Receiving prohibited", text);
        Assert.Contains("Reporting destination required", text);
        Assert.Contains("Regular reports expected", text);
    }

    [Theory]
    [InlineData(DomainIntentProfile.Parked, true)]
    [InlineData(DomainIntentProfile.Active, false)]
    [InlineData(null, false)]
    public void ParkedRecommendationIsOfferedOnlyForTheOriginalParkedBaseline(DomainIntentProfile? profile, bool offered)
    {
        var dialog = new DomainBaselineDefinitionDialog();
        typeof(DomainBaselineDefinitionDialog).GetProperty(nameof(DomainBaselineDefinitionDialog.Current))!
            .SetValue(dialog, new DomainBaseline { Name = "Renamed", SystemIntentProfile = profile });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        using var builder = new RenderTreeBuilder();
        typeof(DomainBaselineDefinitionDialog).GetMethod("BuildRenderTree", flags)!.Invoke(dialog, [builder]);
        Assert.Equal(offered, RenderedText(builder).Contains("Use Parked recommendation", StringComparison.Ordinal));
    }

    [Fact]
    public void ParkedRecommendationReplacesSettingsButKeepsTheAdministratorsName()
    {
        var dialog = new DomainBaselineDefinitionDialog();
        typeof(DomainBaselineDefinitionDialog).GetProperty(nameof(DomainBaselineDefinitionDialog.Current))!
            .SetValue(dialog, new DomainBaseline
            {
                Name = "Renamed", SystemIntentProfile = DomainIntentProfile.Parked,
                SendingProhibited = false, ReceivingProhibited = false, RequireDmarcReporting = false,
                ExpectRegularReports = true, TargetDmarcPolicy = DmarcPolicyLevel.None,
                TargetDmarcSubdomainPolicy = DmarcPolicyLevel.Quarantine
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var type = typeof(DomainBaselineDefinitionDialog);
        type.GetMethod("OnInitialized", flags)!.Invoke(dialog, null);
        type.GetMethod("UseParkedRecommendation", flags)!.Invoke(dialog, null);
        Assert.Equal("Renamed", type.GetField("_name", flags)!.GetValue(dialog));
        Assert.Equal(true, type.GetField("_sending", flags)!.GetValue(dialog));
        Assert.Equal(true, type.GetField("_receiving", flags)!.GetValue(dialog));
        Assert.Equal(true, type.GetField("_destination", flags)!.GetValue(dialog));
        Assert.Equal(false, type.GetField("_reports", flags)!.GetValue(dialog));
        Assert.Equal(DmarcPolicyLevel.Reject, type.GetField("_policy", flags)!.GetValue(dialog));
        Assert.Null(type.GetField("_subdomain", flags)!.GetValue(dialog));
    }

    [Theory]
    [InlineData(DomainIntentProfile.Active)]
    [InlineData(DomainIntentProfile.Alias)]
    public void ReportingRecommendationChangesOnlyTheDestination(DomainIntentProfile profile)
    {
        var dialog = new DomainBaselineDefinitionDialog();
        typeof(DomainBaselineDefinitionDialog).GetProperty(nameof(DomainBaselineDefinitionDialog.Current))!
            .SetValue(dialog, new DomainBaseline
            {
                Name = "Renamed", SystemIntentProfile = profile, SendingProhibited = true,
                ReceivingProhibited = false, RequireDmarcReporting = false, ExpectRegularReports = false,
                TargetDmarcPolicy = DmarcPolicyLevel.Quarantine, TargetDmarcSubdomainPolicy = DmarcPolicyLevel.None
            });
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var type = typeof(DomainBaselineDefinitionDialog);
        type.GetMethod("OnInitialized", flags)!.Invoke(dialog, null);
        using var builder = new RenderTreeBuilder();
        type.GetMethod("BuildRenderTree", flags)!.Invoke(dialog, [builder]);
        Assert.Contains("Require report destination", RenderedText(builder));
        type.GetMethod("UseReportingRecommendation", flags)!.Invoke(dialog, null);
        Assert.Equal("Renamed", type.GetField("_name", flags)!.GetValue(dialog));
        Assert.Equal(true, type.GetField("_sending", flags)!.GetValue(dialog));
        Assert.Equal(false, type.GetField("_receiving", flags)!.GetValue(dialog));
        Assert.Equal(true, type.GetField("_destination", flags)!.GetValue(dialog));
        Assert.Equal(false, type.GetField("_reports", flags)!.GetValue(dialog));
        Assert.Equal(DmarcPolicyLevel.Quarantine, type.GetField("_policy", flags)!.GetValue(dialog));
        Assert.Equal(DmarcPolicyLevel.None, type.GetField("_subdomain", flags)!.GetValue(dialog));
    }

#pragma warning disable BL0006
    private static string RenderedText(RenderTreeBuilder builder)
    {
        var result = new System.Text.StringBuilder();
        var frames = builder.GetFrames();
        for (var index = 0; index < frames.Count; index++)
        {
            var frame = frames.Array[index];
            if (frame.FrameType == RenderTreeFrameType.Text) result.Append(frame.TextContent);
            if (frame.FrameType == RenderTreeFrameType.Markup) result.Append(frame.MarkupContent);
            if (frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeValue is RenderFragment fragment)
            {
                using var nested = new RenderTreeBuilder();
                fragment(nested);
                result.Append(RenderedText(nested));
            }
        }
        return result.ToString();
    }
#pragma warning restore BL0006

    [Fact]
    public void BulkOverrideChangesOnlyChosenFieldIncludingInheritance()
    {
        var domain = new Domain { Name = "example.test", IsMonitored = true, SendingProhibitedOverride = true,
            ReceivingProhibitedOverride = false, RequireDmarcReportingOverride = true, ExpectRegularReportsOverride = false };
        var change = new DomainBaselineBulkOverride(DomainBaselineField.Sending, null).Apply(domain);
        Assert.Null(change.SendingProhibited);
        Assert.False(change.ReceivingProhibited);
        Assert.True(change.RequireDmarcReporting);
        Assert.False(change.ExpectRegularReports);
        Assert.True(domain.IsMonitored);
    }

    [Fact]
    public async Task BulkOverrideCanUseDomainEditPermissionAndPreservesOtherFields()
    {
        var (connection, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            int id;
            await using (var seed = Context(connection))
            {
                await seed.Database.MigrateAsync();
                var domain = new Domain { Name = "bulk.test", IsMonitored = true, SendingProhibitedOverride = true,
                    ReceivingProhibited = true, ReceivingProhibitedOverride = false, RequireDmarcReportingOverride = true,
                    DomainBaseline = new DomainBaseline { Name = "Bulk", SendingProhibited = true } };
                seed.Domains.Add(domain);
                await seed.SaveChangesAsync();
                id = domain.Id;
            }
            await using var review = Context(connection);
            var before = await review.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync();
            var settings = await review.DnsRecordSettings.AsNoTracking().SingleAsync();
            var overrides = new DomainBaselineBulkOverride(DomainBaselineField.Sending, null).Apply(before);
            var token = DomainBaselineReview.Assignment(before, before.DomainBaseline, overrides, settings);
            await using (var save = Context(connection))
                await DomainBaselineAssignmentService.SetDomainAsync(save, User(),
                    new PolicyNamedAuthorizationService(nameof(Permission.DomainsEdit)), TestActors.Admin, id,
                    before.DomainBaselineId, overrides, preview: token, overridesOnly: true);
            await using var verify = Context(connection);
            var after = await verify.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync();
            Assert.Null(after.SendingProhibitedOverride);
            Assert.False(after.ReceivingProhibitedOverride);
            Assert.True(after.ReceivingProhibited);
            Assert.True(after.RequireDmarcReportingOverride);
            Assert.True(after.IsMonitored);
            Assert.Equal(before.DomainBaselineId, after.DomainBaselineId);
            verify.Domains.Add(new Domain { Name = "legacy.test", IntentProfile = DomainIntentProfile.Parked });
            await verify.SaveChangesAsync();
            var legacy = await verify.Domains.AsNoTracking().WithBaselineExpectations().SingleAsync(d => d.Name == "legacy.test");
            var legacyOverride = new DomainBaselineBulkOverride(DomainBaselineField.Receiving, true).Apply(legacy);
            var legacyToken = DomainBaselineReview.Assignment(legacy, null, legacyOverride, settings);
            await using (var save = Context(connection))
                await DomainBaselineAssignmentService.SetDomainAsync(save, User(),
                    new PolicyNamedAuthorizationService(nameof(Permission.DomainsEdit)), TestActors.Admin, legacy.Id,
                    null, legacyOverride, preview: legacyToken, overridesOnly: true);
            Assert.Equal(DomainIntentProfile.Parked, (await verify.Domains.AsNoTracking().SingleAsync(d => d.Id == legacy.Id)).IntentProfile);
        }
    }
}
