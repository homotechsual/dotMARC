using System.Security.Claims;
using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Baselines;

public sealed record DomainBaselineInput(
    string Name, bool? SendingProhibited, bool? ReceivingProhibited,
    bool? RequireDmarcReporting, bool? ExpectRegularReports,
    DmarcPolicyLevel? TargetDmarcPolicy, DmarcPolicyLevel? TargetDmarcSubdomainPolicy);

public static class DomainBaselineService
{
    public static async Task<int> SaveAsync(DotMarcDbContext db, ClaimsPrincipal user,
        IAuthorizationService authorization, AuditActor actor, int? id, DomainBaselineInput input,
        CancellationToken cancellationToken = default, string? preview = null)
    {
        if (!await BaselineAccess.MayChangeSystemAsync(user, authorization).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Only unrestricted baseline managers can edit shared definitions.");

        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 128)
            throw new ArgumentException("The baseline name must be between 1 and 128 characters.", nameof(input));
        if ((input.TargetDmarcPolicy is { } policy && !Enum.IsDefined(policy))
            || (input.TargetDmarcSubdomainPolicy is { } sub && !Enum.IsDefined(sub))
            || (input.TargetDmarcPolicy is null && input.TargetDmarcSubdomainPolicy is not null))
            throw new ArgumentException("The DMARC target is invalid.", nameof(input));

        await using var transaction = await DomainBaselineReview.LockAsync(db, cancellationToken).ConfigureAwait(false);
        var reviewedBaseline = id is null ? null : await db.DomainBaselines.AsNoTracking()
            .SingleOrDefaultAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
        var reviewedDomains = id is null ? [] : await db.Domains.AsNoTracking().WithBaselineExpectations()
            .Where(d => d.DomainBaselineId == id || d.Groups.Any(g => g.DomainBaselineId == id))
            .AsSplitQuery().ToListAsync(cancellationToken).ConfigureAwait(false);
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken).ConfigureAwait(false);
        if (id is not null && reviewedBaseline is null) throw new StaleBaselinePreviewException();
        DomainBaselineReview.Check(preview, DomainBaselineReview.Definition(reviewedBaseline, input, reviewedDomains, settings));
        db.ChangeTracker.Clear();
        var baseline = id is null
            ? new DomainBaseline { Name = name }
            : await db.DomainBaselines.SingleAsync(b => b.Id == id, cancellationToken).ConfigureAwait(false);
        var changes = new AuditChanges()
            .Field("Name", id is null ? null : baseline.Name, name)
            .Field("No sending", baseline.SendingProhibited, input.SendingProhibited)
            .Field("No receiving", baseline.ReceivingProhibited, input.ReceivingProhibited)
            .Field("Require DMARC reporting destination", baseline.RequireDmarcReporting, input.RequireDmarcReporting)
            .Field("Regular reports", baseline.ExpectRegularReports, input.ExpectRegularReports)
            .Field("DMARC policy target", baseline.TargetDmarcPolicy, input.TargetDmarcPolicy)
            .Field("DMARC subdomain target", baseline.TargetDmarcSubdomainPolicy, input.TargetDmarcSubdomainPolicy)
            .Field("Upgrade recommendation review pending", baseline.NeedsRecommendationReview, false);
        if (!changes.Any) { await transaction.CommitAsync(cancellationToken).ConfigureAwait(false); return baseline.Id; }

        var affected = id is null ? [] : await db.Domains
            .Include(d => d.DomainBaseline).Include(d => d.Groups).ThenInclude(g => g.DomainBaseline)
            .Where(d => d.DomainBaselineId == id || d.Groups.Any(g => g.DomainBaselineId == id))
            .AsSplitQuery().ToListAsync(cancellationToken).ConfigureAwait(false);
        var before = affected.ToDictionary(d => d.Id, DomainBaselineResolver.Resolve);
        baseline.Name = name;
        baseline.SendingProhibited = input.SendingProhibited;
        baseline.ReceivingProhibited = input.ReceivingProhibited;
        baseline.RequireDmarcReporting = input.RequireDmarcReporting;
        baseline.ExpectRegularReports = input.ExpectRegularReports;
        baseline.TargetDmarcPolicy = input.TargetDmarcPolicy;
        baseline.TargetDmarcSubdomainPolicy = input.TargetDmarcSubdomainPolicy;
        baseline.NeedsRecommendationReview = false;
        foreach (var domain in affected)
            DomainBaselineAssignmentService.Invalidate(domain, before[domain.Id], DomainBaselineResolver.Resolve(domain));

        void Record() => AuditLog.Record(db, actor, AuditActions.DomainBaselineSaved,
            new AuditTarget("DomainBaseline", baseline.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), baseline.Name),
            $"Saved baseline definition {baseline.Name}. No assignments or DNS were changed.", changes);
        if (id is null)
        {
            db.DomainBaselines.Add(baseline);
            await AuditLog.SaveAndRecordAsync(db, Record, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            Record();
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return baseline.Id;
    }
}
