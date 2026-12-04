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
        var domain = await context.Domains.SingleOrDefaultAsync(candidate => candidate.Id == domainId, cancellationToken).ConfigureAwait(false);
        if (domain is null) return false;
        var changes = new AuditChanges()
            .Field("Intent profile", domain.IntentProfile?.ToString() ?? "inherit", profile?.ToString() ?? "inherit")
            .Field("Regular reports override", domain.ExpectRegularReportsOverride?.ToString() ?? "inherit", expectRegularReportsOverride?.ToString() ?? "inherit");
        if (!changes.Any) return true;
        domain.IntentProfile = profile;
        domain.ExpectRegularReportsOverride = expectRegularReportsOverride;
        AuditLog.Record(context, actor, AuditActions.DomainIntentProfileSaved, AuditTarget.For(domain),
            $"Changed intent profile for {domain.Name}. DNS was not changed.", changes);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return true;
    }

    public static async Task<bool> SetGroupAsync(DotMarcDbContext context, AuditActor actor, int groupId,
        DomainIntentProfile? profile, CancellationToken cancellationToken = default)
    {
        Validate(profile);
        var group = await context.Groups.SingleOrDefaultAsync(candidate => candidate.Id == groupId, cancellationToken).ConfigureAwait(false);
        if (group is null) return false;
        var changes = new AuditChanges()
            .Field("Intent profile", group.IntentProfile?.ToString() ?? "unassigned", profile?.ToString() ?? "unassigned");
        if (!changes.Any) return true;
        group.IntentProfile = profile;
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
