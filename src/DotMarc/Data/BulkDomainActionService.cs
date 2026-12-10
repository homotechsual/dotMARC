using System.Security.Claims;
using DotMarc.Audit;
using DotMarc.Baselines;
using DotMarc.Dns;
using DotMarc.DnsPush;
using DotMarc.Graph;
using DotMarc.Ingestion;
using DotMarc.Portal;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DotMarc.Data;

public enum BulkDomainAction { Remove, AddGroups, RemoveGroups, AddTags, RemoveTags, RecheckProviders, CheckDns, SetTarget, ApplyMailPreset, SetMailExpectations, SetBaseline, SetBaselineOverride }
public enum DomainActionOutcome { Succeeded, Skipped, Failed }
public sealed record DomainActionResult(int DomainId, DomainActionOutcome Outcome, string Message);
public sealed record BulkDomainActionRequest(BulkDomainAction Action, IReadOnlyCollection<int> AssignmentIds, DmarcTarget? Target = null,
    DomainMailPreset? MailPreset = null, DomainMailExpectations? MailExpectations = null, int? BaselineId = null,
    DomainBaselineBulkOverride? BaselineOverride = null, string? BaselinePreview = null);

public sealed class BulkDomainActionService(
    IDbContextFactory<DotMarcDbContext> factory,
    IAuthorizationService authorization,
    DnsProviderCheckService providerChecks,
    ISpfDnsChecker spf, IMxDnsChecker mx, IDmarcDnsChecker dmarc, ITlsrptDnsChecker tlsrpt, IDkimDnsChecker dkim,
    IOptions<GraphOptions> graph,
    ILogger<BulkDomainActionService> logger)
{
    public static bool NeedsBaselinePreview(BulkDomainAction? action) =>
        action is BulkDomainAction.SetBaseline or BulkDomainAction.SetBaselineOverride;

    public static Permission RequiredPermission(BulkDomainAction action) => action switch
    {
        BulkDomainAction.Remove => Permission.DomainsDelete,
        BulkDomainAction.SetTarget or BulkDomainAction.SetBaseline => Permission.BaselinesManage,
        _ => Permission.DomainsEdit
    };

    public async Task<DomainActionResult> ExecuteAsync(int domainId, BulkDomainActionRequest request,
        ClaimsPrincipal user, AuditActor actor, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(request.Action))
            throw new ArgumentOutOfRangeException(nameof(request));
        if (ClientPortalGate.IsPortalUser(user) ||
            !(await authorization.AuthorizeAsync(user, nameof(Permission.DomainsView))).Succeeded ||
            !(await authorization.AuthorizeAsync(user, RequiredPermission(request.Action).ToString())).Succeeded)
            return new(domainId, DomainActionOutcome.Skipped, "You no longer have permission for this action.");

        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var scope = PortalData.ScopedGroupIds(user);
            var domain = await db.Domains.WithBaselineExpectations().Include(domain => domain.Tags).Include(domain => domain.DkimRecords).AsSplitQuery()
                .SingleOrDefaultAsync(domain => domain.Id == domainId &&
                    (scope.Count == 0 || domain.Groups.Any(group => scope.Contains(group.Id))), cancellationToken);
            if (domain is null)
                return new(domainId, DomainActionOutcome.Skipped, "Domain no longer exists or is outside your current scope.");

            var assignments = request.AssignmentIds.Distinct().ToArray();
            switch (request.Action)
            {
                case BulkDomainAction.SetBaseline:
                    await using (var baselineDb = await factory.CreateDbContextAsync(cancellationToken))
                    await DomainBaselineAssignmentService.SetDomainAsync(baselineDb, user, authorization, actor, domainId, request.BaselineId,
                        new(domain.SendingProhibitedOverride, domain.ReceivingProhibitedOverride,
                            domain.RequireDmarcReportingOverride, domain.ExpectRegularReportsOverride), cancellationToken, request.BaselinePreview);
                    return new(domainId, DomainActionOutcome.Succeeded, "Baseline saved. Existing domain overrides were preserved; DNS was not changed.");
                case BulkDomainAction.SetBaselineOverride:
                    if (request.BaselineOverride is not { } overrideChoice || !Enum.IsDefined(overrideChoice.Field))
                        return new(domainId, DomainActionOutcome.Skipped, "Choose an expectation to change.");
                    await using (var baselineDb = await factory.CreateDbContextAsync(cancellationToken))
                    await DomainBaselineAssignmentService.SetDomainAsync(baselineDb, user, authorization, actor, domainId,
                        domain.DomainBaselineId, overrideChoice.Apply(domain), cancellationToken, request.BaselinePreview, overridesOnly: true);
                    return new(domainId, DomainActionOutcome.Succeeded, "Expectation override saved. Monitoring and DNS were not changed.");
                case BulkDomainAction.ApplyMailPreset:
                    if (request.MailPreset is not { } preset || !Enum.IsDefined(preset))
                        return new(domainId, DomainActionOutcome.Skipped, "Choose a valid mail preset.");
                    var proposed = new Domain
                    {
                        Name = domain.Name, SendingProhibited = domain.SendingProhibited,
                        ReceivingProhibited = domain.ReceivingProhibited, RequireDmarcReporting = domain.RequireDmarcReporting,
                        IsMonitored = domain.IsMonitored
                    };
                    DomainMailPresets.Apply(proposed, preset);
                    await DomainManagementService.SetMailExpectationsAsync(db, actor, domainId, proposed.SendingProhibited,
                        proposed.ReceivingProhibited, proposed.RequireDmarcReporting, proposed.IsMonitored, cancellationToken,
                        updateSendingOverride: preset is DomainMailPreset.NoEmail or DomainMailPreset.NoSending,
                        updateReceivingOverride: preset is DomainMailPreset.NoEmail or DomainMailPreset.NoReceiving,
                        updateReportingOverride: false);
                    return new(domainId, DomainActionOutcome.Succeeded, "Preset saved. Run health checks to verify DNS; nothing was published.");
                case BulkDomainAction.SetMailExpectations:
                {
                    if (request.MailExpectations is not { } expectations)
                        return new(domainId, DomainActionOutcome.Skipped, "Mail expectations are required.");
                    await using var expectationsDb = await factory.CreateDbContextAsync(cancellationToken);
                    await using var transaction = await DomainBaselineReview.LockAsync(expectationsDb, cancellationToken);
                    var reviewed = await expectationsDb.Domains.AsNoTracking().WithBaselineExpectations().AsSplitQuery()
                        .SingleOrDefaultAsync(d => d.Id == domainId, cancellationToken);
                    if (reviewed is null) throw new StaleBaselinePreviewException();
                    if (!BaselineAccess.MayChangeDomain(user, reviewed.Groups.Select(g => g.Id).ToArray()))
                        throw new UnauthorizedAccessException();
                    var reviewedSettings = await expectationsDb.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken);
                    DomainBaselineReview.Check(request.BaselinePreview,
                        DomainBaselineReview.MailExpectations(reviewed, expectations, reviewedSettings));
                    await DomainManagementService.SetMailExpectationsAsync(expectationsDb, actor, domainId, expectations.SendingProhibited,
                        expectations.ReceivingProhibited, expectations.RequireDmarcReporting, expectations.ExpectRegularReports, cancellationToken,
                        expectations.UpdateExpectRegularReportsOverride, expectations.ExpectRegularReportsOverride,
                        expectations.UpdateSendingOverride, expectations.UpdateReceivingOverride, expectations.UpdateReportingOverride,
                        expectations.UseNullableOverrides, expectations.SendingOverride, expectations.ReceivingOverride, expectations.ReportingOverride);
                    await transaction.CommitAsync(cancellationToken);
                    return new(domainId, DomainActionOutcome.Succeeded, "Mail expectations saved. DNS was not changed.");
                }
                case BulkDomainAction.Remove:
                    await DomainManagementService.RemoveDomainAsync(db, actor, domainId, cancellationToken);
                    break;
                case BulkDomainAction.AddGroups:
                case BulkDomainAction.RemoveGroups:
                    if (assignments.Length == 0 || assignments.Any(id => scope.Count > 0 && !scope.Contains(id)) ||
                        await db.Groups.CountAsync(group => assignments.Contains(group.Id), cancellationToken) != assignments.Length)
                        return new(domainId, DomainActionOutcome.Skipped, "Choose existing groups within your current scope.");
                    var visible = domain.Groups.Where(group => scope.Count == 0 || scope.Contains(group.Id)).Select(group => group.Id);
                    var requested = request.Action == BulkDomainAction.AddGroups
                        ? visible.Union(assignments).ToArray()
                        : visible.Except(assignments).ToArray();
                    var groupResult = await GroupManagementService.SetScopedDomainGroupsAsync(db, actor, domainId, scope, requested, cancellationToken);
                    if (groupResult != GroupManagementService.SetScopedDomainGroupsResult.Updated)
                        return new(domainId, DomainActionOutcome.Skipped, groupResult == GroupManagementService.SetScopedDomainGroupsResult.LastAccessibleGroup
                            ? "Keep at least one of your accessible groups." : "Domain or groups are no longer available.");
                    break;
                case BulkDomainAction.AddTags:
                case BulkDomainAction.RemoveTags:
                    if (assignments.Length == 0 || await db.Tags.CountAsync(tag => tag.SystemIntentProfile == null && assignments.Contains(tag.Id), cancellationToken) != assignments.Length)
                        return new(domainId, DomainActionOutcome.Skipped, "Choose existing tags.");
                    var tags = domain.Tags.Where(tag => tag.SystemIntentProfile is null).Select(tag => tag.Id);
                    var requestedTags = request.Action == BulkDomainAction.AddTags ? tags.Union(assignments) : tags.Except(assignments);
                    await TagManagementService.SetDomainTagsAsync(db, actor, domainId, requestedTags.ToArray(), cancellationToken);
                    break;
                case BulkDomainAction.SetTarget:
                    if (request.Target is { } target && (!Enum.IsDefined(target.Policy) ||
                        target.SubdomainPolicy is { } subdomain && !Enum.IsDefined(subdomain)))
                        return new(domainId, DomainActionOutcome.Skipped, "Choose a valid DMARC target.");
                    await DmarcTargetService.SetDomainAsync(db, actor, domainId, request.Target, cancellationToken);
                    break;
                case BulkDomainAction.RecheckProviders:
                    var provider = await providerChecks.CheckAsync(domainId, scope, cancellationToken);
                    return new(domainId, provider.Succeeded ? DomainActionOutcome.Succeeded : DomainActionOutcome.Failed,
                        provider.Error ?? "Provider check completed. DNS records were not changed.");
                case BulkDomainAction.CheckDns:
                    if (string.IsNullOrWhiteSpace(graph.Value.MailboxAddress))
                        return new(domainId, DomainActionOutcome.Skipped, "Configure the reporting mailbox before running DNS checks.");
                    try
                    {
                        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        timeout.CancelAfter(TimeSpan.FromMinutes(2));
                        await PollingService.RunSingleSpfCheckAsync(domain, spf, timeout.Token);
                        await PollingService.RunSingleMxCheckAsync(domain, mx, timeout.Token);
                        await PollingService.RunSingleDmarcCheckAsync(domain, dmarc, graph.Value.MailboxAddress, timeout.Token);
                        await PollingService.RunSingleDmarcAuthorizationCheckAsync(domain, dmarc, graph.Value.MailboxAddress, timeout.Token);
                        await PollingService.RunSingleTlsrptCheckAsync(domain, tlsrpt, graph.Value.MailboxAddress, timeout.Token);
                        await PollingService.RunSingleDkimCheckAsync(domain, dkim, timeout.Token);
                    }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        db.ChangeTracker.DetectChanges();
                        foreach (var property in db.Entry(domain).Properties)
                        {
                            if (property.Metadata.Name is not (nameof(Domain.DmarcCheckFailedUtc) or nameof(Domain.SpfCheckFailedUtc) or nameof(Domain.MxCheckFailedUtc)
                                or nameof(Domain.DmarcAuthorizationCheckFailedUtc) or nameof(Domain.TlsrptCheckFailedUtc) or nameof(Domain.DkimCheckFailedUtc))
                                || property.CurrentValue is null)
                                property.IsModified = false;
                        }
                        await db.SaveChangesAsync(cancellationToken);
                        throw;
                    }
                    await db.SaveChangesAsync(cancellationToken);
                    return new(domainId, DomainActionOutcome.Succeeded, "DNS checks completed; review the resulting statuses. No DNS or hosting changes were made.");
            }
            return new(domainId, DomainActionOutcome.Succeeded, "Action completed.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (UnauthorizedAccessException)
        {
            return new(domainId, DomainActionOutcome.Skipped, "You no longer have permission for this action.");
        }
        catch (StaleBaselinePreviewException ex)
        {
            return new(domainId, DomainActionOutcome.Skipped, ex.Message);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or Npgsql.NpgsqlException
            or DbUpdateException or HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
        {
            logger.LogWarning(exception, "Domain action {Action} failed for domain {DomainId}", request.Action, domainId);
            return new(domainId, DomainActionOutcome.Failed, "Action failed or timed out. Refresh the domain before retrying; completed domains are not rolled back.");
        }
    }
}
