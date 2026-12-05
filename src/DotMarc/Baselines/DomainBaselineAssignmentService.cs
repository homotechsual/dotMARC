using System.Security.Claims;
using DotMarc.Audit;
using DotMarc.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Baselines;

public sealed record DomainBaselineOverrides(bool? SendingProhibited, bool? ReceivingProhibited,
    bool? RequireDmarcReporting, bool? ExpectRegularReports);

public enum DomainBaselineField { Sending, Receiving, ReportingDestination, RegularReports }

public sealed record DomainBaselineBulkOverride(DomainBaselineField Field, bool? Value)
{
    public DomainBaselineOverrides Apply(Domain domain) => new(
        Field == DomainBaselineField.Sending ? Value : domain.SendingProhibitedOverride,
        Field == DomainBaselineField.Receiving ? Value : domain.ReceivingProhibitedOverride,
        Field == DomainBaselineField.ReportingDestination ? Value : domain.RequireDmarcReportingOverride,
        Field == DomainBaselineField.RegularReports ? Value : domain.ExpectRegularReportsOverride);
}

public static class DomainBaselineAssignmentService
{
    private static IQueryable<Domain> Domains(DotMarcDbContext db) => db.Domains
        .Include(d => d.DomainBaseline).Include(d => d.Groups).ThenInclude(g => g.DomainBaseline).AsSplitQuery();

    public static async Task SetDomainAsync(DotMarcDbContext db, ClaimsPrincipal user, IAuthorizationService authorization,
        AuditActor actor, int domainId, int? baselineId, DomainBaselineOverrides overrides,
        CancellationToken cancellationToken = default, string? preview = null, bool overridesOnly = false)
    {
        async Task<bool> MayChangeAsync(IReadOnlyCollection<int> groups) => overridesOnly
            ? (await authorization.AuthorizeAsync(user, nameof(Permission.DomainsEdit)).ConfigureAwait(false)).Succeeded
                && BaselineAccess.MayChangeDomain(user, groups)
            : await BaselineAccess.MayChangeDomainAsync(user, authorization, groups).ConfigureAwait(false);
        var authorizedGroupIds = await db.Domains.AsNoTracking().Where(d => d.Id == domainId)
            .SelectMany(d => d.Groups.Select(g => g.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (!await MayChangeAsync(authorizedGroupIds).ConfigureAwait(false))
            throw new UnauthorizedAccessException();
        await using var transaction = await DomainBaselineReview.LockAsync(db, cancellationToken).ConfigureAwait(false);
        var reviewedDomain = await Domains(db).AsNoTracking().SingleOrDefaultAsync(d => d.Id == domainId, cancellationToken).ConfigureAwait(false);
        if (reviewedDomain is null) throw new StaleBaselinePreviewException();
        if (!await MayChangeAsync(reviewedDomain.Groups.Select(g => g.Id).ToArray()).ConfigureAwait(false))
            throw new UnauthorizedAccessException();
        if (overridesOnly && reviewedDomain.DomainBaselineId != baselineId) throw new StaleBaselinePreviewException();
        var reviewedSelected = baselineId is null ? null : await db.DomainBaselines.AsNoTracking()
            .SingleOrDefaultAsync(b => b.Id == baselineId, cancellationToken).ConfigureAwait(false);
        if (baselineId is not null && reviewedSelected is null) throw new StaleBaselinePreviewException();
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken).ConfigureAwait(false);
        DomainBaselineReview.Check(preview, DomainBaselineReview.Assignment(reviewedDomain, reviewedSelected, overrides, settings));
        db.ChangeTracker.Clear();
        var domain = await Domains(db).SingleAsync(d => d.Id == domainId, cancellationToken).ConfigureAwait(false);
        var baseline = baselineId is null ? null : await db.DomainBaselines.SingleAsync(b => b.Id == baselineId, cancellationToken).ConfigureAwait(false);
        var before = DomainBaselineResolver.Resolve(domain);
        var changes = new AuditChanges()
            .Field("Baseline", domain.DomainBaseline?.Name, baseline?.Name)
            .Field("No sending override", domain.SendingProhibitedOverride, overrides.SendingProhibited)
            .Field("No receiving override", domain.ReceivingProhibitedOverride, overrides.ReceivingProhibited)
            .Field("Reporting destination override", domain.RequireDmarcReportingOverride, overrides.RequireDmarcReporting)
            .Field("Regular reports override", domain.ExpectRegularReportsOverride, overrides.ExpectRegularReports);
        if (!changes.Any) { await transaction.CommitAsync(cancellationToken).ConfigureAwait(false); return; }
        if (!overridesOnly)
        {
            domain.DomainBaseline = baseline;
            domain.DomainBaselineId = baseline?.Id;
            domain.IntentProfile = baseline?.SystemIntentProfile;
        }
        if (domain.SendingProhibitedOverride != overrides.SendingProhibited && overrides.SendingProhibited is { } sending) domain.SendingProhibited = sending;
        if (domain.ReceivingProhibitedOverride != overrides.ReceivingProhibited && overrides.ReceivingProhibited is { } receiving) domain.ReceivingProhibited = receiving;
        if (domain.RequireDmarcReportingOverride != overrides.RequireDmarcReporting && overrides.RequireDmarcReporting is { } reporting) domain.RequireDmarcReporting = reporting;
        domain.SendingProhibitedOverride = overrides.SendingProhibited;
        domain.ReceivingProhibitedOverride = overrides.ReceivingProhibited;
        domain.RequireDmarcReportingOverride = overrides.RequireDmarcReporting;
        domain.ExpectRegularReportsOverride = overrides.ExpectRegularReports;
        Invalidate(domain, before, DomainBaselineResolver.Resolve(domain));
        AuditLog.Record(db, actor, AuditActions.DomainIntentProfileSaved, AuditTarget.For(domain),
            $"Changed baseline assignment for {domain.Name}. DNS was not changed.", changes);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task SetGroupAsync(DotMarcDbContext db, ClaimsPrincipal user, IAuthorizationService authorization,
        AuditActor actor, int groupId, int? baselineId, CancellationToken cancellationToken = default, string? preview = null)
    {
        if (!await BaselineAccess.MayChangeGroupAsync(user, authorization, groupId).ConfigureAwait(false))
            throw new UnauthorizedAccessException();
        await using var transaction = await DomainBaselineReview.LockAsync(db, cancellationToken).ConfigureAwait(false);
        var reviewedGroup = await db.Groups.AsNoTracking().Include(g => g.DomainBaseline)
            .SingleOrDefaultAsync(g => g.Id == groupId, cancellationToken).ConfigureAwait(false);
        var reviewedDomains = await Domains(db).AsNoTracking().Where(d => d.Groups.Any(g => g.Id == groupId))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var reviewedSelected = baselineId is null ? null : await db.DomainBaselines.AsNoTracking()
            .SingleOrDefaultAsync(b => b.Id == baselineId, cancellationToken).ConfigureAwait(false);
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken).ConfigureAwait(false);
        if (reviewedGroup is null || baselineId is not null && reviewedSelected is null) throw new StaleBaselinePreviewException();
        DomainBaselineReview.Check(preview, DomainBaselineReview.GroupAssignment(reviewedGroup, reviewedDomains, reviewedSelected, settings));
        db.ChangeTracker.Clear();
        var group = await db.Groups.Include(g => g.DomainBaseline).SingleAsync(g => g.Id == groupId, cancellationToken).ConfigureAwait(false);
        var baseline = baselineId is null ? null : await db.DomainBaselines.SingleAsync(b => b.Id == baselineId, cancellationToken).ConfigureAwait(false);
        if (group.DomainBaselineId == baselineId) { await transaction.CommitAsync(cancellationToken).ConfigureAwait(false); return; }
        var domains = await Domains(db).Where(d => d.Groups.Any(g => g.Id == groupId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var before = domains.ToDictionary(d => d.Id, DomainBaselineResolver.Resolve);
        var changes = new AuditChanges().Field("Baseline", group.DomainBaseline?.Name, baseline?.Name);
        group.DomainBaseline = baseline;
        group.DomainBaselineId = baseline?.Id;
        group.IntentProfile = baseline?.SystemIntentProfile;
        foreach (var domain in domains) Invalidate(domain, before[domain.Id], DomainBaselineResolver.Resolve(domain));
        AuditLog.Record(db, actor, AuditActions.DomainIntentProfileSaved, AuditTarget.For(group),
            $"Changed baseline assignment for {group.Name}. DNS was not changed.", changes);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public static void Invalidate(Domain domain, BaselineExpectations before, BaselineExpectations after)
    {
        if (before.SendingProhibited.Value != after.SendingProhibited.Value)
        {
            domain.DkimCheckStatus = DkimCheckStatus.NotConfigured;
            domain.DkimCheckDetail = null;
            domain.DkimCheckedUtc = null;
            domain.DkimCheckFailedUtc = null;
        }
        if (before.RequireDmarcReporting.Value != after.RequireDmarcReporting.Value)
        {
            domain.DmarcCheckStatus = DmarcCheckStatus.NotChecked;
            domain.DmarcCheckDetail = null;
            domain.DmarcCheckedUtc = null;
            domain.DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.NotChecked;
            domain.DmarcAuthorizationCheckDetail = null;
            domain.DmarcAuthorizationCheckedUtc = null;
            domain.DmarcAuthorizationCheckFailedUtc = null;
        }
    }
}
