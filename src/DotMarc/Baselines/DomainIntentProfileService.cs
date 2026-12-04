using DotMarc.Audit;
using DotMarc.Data;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Baselines;

public static class DomainIntentProfileService
{
    public static async Task<bool> SetDomainAsync(DotMarcDbContext context, AuditActor actor, int domainId,
        DomainIntentProfile? profile, bool? expectRegularReportsOverride, CancellationToken cancellationToken = default)
    {
        Validate(profile);
        var domain = await context.Domains.Include(d => d.DomainBaseline).Include(d => d.Groups).ThenInclude(g => g.DomainBaseline)
            .SingleOrDefaultAsync(candidate => candidate.Id == domainId, cancellationToken).ConfigureAwait(false);
        if (domain is null) return false;
        var baseline = profile is null ? null : await context.DomainBaselines
            .SingleAsync(b => b.SystemIntentProfile == profile, cancellationToken).ConfigureAwait(false);
        var changes = new AuditChanges()
            .Field("Intent profile", domain.IntentProfile?.ToString() ?? "inherit", profile?.ToString() ?? "inherit")
            .Field("Baseline", domain.DomainBaseline?.Name, baseline?.Name)
            .Field("Regular reports override", domain.ExpectRegularReportsOverride?.ToString() ?? "inherit", expectRegularReportsOverride?.ToString() ?? "inherit");
        if (!changes.Any) return true;
        var before = DomainBaselineResolver.Resolve(domain);
        domain.IntentProfile = profile;
        domain.DomainBaseline = baseline;
        domain.DomainBaselineId = baseline?.Id;
        domain.ExpectRegularReportsOverride = expectRegularReportsOverride;
        DomainBaselineAssignmentService.Invalidate(domain, before, DomainBaselineResolver.Resolve(domain));
        AuditLog.Record(context, actor, AuditActions.DomainIntentProfileSaved, AuditTarget.For(domain),
            $"Changed intent profile for {domain.Name}. DNS was not changed.", changes);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public static async Task<bool> SetGroupAsync(DotMarcDbContext context, AuditActor actor, int groupId,
        DomainIntentProfile? profile, CancellationToken cancellationToken = default)
    {
        Validate(profile);
        var group = await context.Groups.Include(g => g.DomainBaseline).SingleOrDefaultAsync(candidate => candidate.Id == groupId, cancellationToken).ConfigureAwait(false);
        if (group is null) return false;
        var baseline = profile is null ? null : await context.DomainBaselines
            .SingleAsync(b => b.SystemIntentProfile == profile, cancellationToken).ConfigureAwait(false);
        var changes = new AuditChanges()
            .Field("Intent profile", group.IntentProfile?.ToString() ?? "unassigned", profile?.ToString() ?? "unassigned")
            .Field("Baseline", group.DomainBaseline?.Name, baseline?.Name);
        if (!changes.Any) return true;
        var domains = await context.Domains.Include(d => d.DomainBaseline).Include(d => d.Groups).ThenInclude(g => g.DomainBaseline)
            .Where(d => d.Groups.Any(g => g.Id == groupId)).AsSplitQuery().ToListAsync(cancellationToken).ConfigureAwait(false);
        var before = domains.ToDictionary(d => d.Id, DomainBaselineResolver.Resolve);
        group.IntentProfile = profile;
        group.DomainBaseline = baseline;
        group.DomainBaselineId = baseline?.Id;
        foreach (var domain in domains) DomainBaselineAssignmentService.Invalidate(domain, before[domain.Id], DomainBaselineResolver.Resolve(domain));
        AuditLog.Record(context, actor, AuditActions.DomainIntentProfileSaved, AuditTarget.For(group),
            $"Changed intent profile for {group.Name}. DNS was not changed.", changes);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private static void Validate(DomainIntentProfile? profile)
    {
        if (profile is { } value && !Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(profile));
    }
}
