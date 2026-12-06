using System.Security.Claims;
using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.DnsPush;
using DotMarc.Notifications;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Baselines;

public static class ManagedDmarcIntent
{
    public static string Snapshot(Domain domain, DnsRecordSettings settings) =>
        DomainBaselineReview.Assignment(domain, domain.DomainBaseline,
            new(domain.SendingProhibitedOverride, domain.ReceivingProhibitedOverride,
                domain.RequireDmarcReportingOverride, domain.ExpectRegularReportsOverride), settings);

    public static bool PreservesUnrelatedValues(DnsChangePlan plan, IReadOnlyDictionary<string, string?>? overrides = null)
    {
        foreach (var change in plan.Changes)
        {
            if (change.ExistingRecordType == "CNAME") continue;
            var oldValues = change.ValuesToRemove ?? (change.ExistingValue is null ? [] : [change.ExistingValue]);
            var expected = DmarcTagList.Parse(change.DesiredValue);
            var remaining = expected.Where(tag => !tag.IsNamed("v") && !tag.IsNamed("p")
                && !tag.IsNamed("sp") && !tag.IsNamed("np") && !tag.IsNamed("rua")).ToList();
            var desiredRua = expected.Where(tag => tag.IsNamed("rua")).SelectMany(tag => tag.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToList();
            foreach (var old in oldValues)
            {
                foreach (var tag in DmarcTagList.Parse(old))
                {
                    if (tag.IsNamed("v") || tag.IsNamed("p") || tag.IsNamed("sp") || tag.IsNamed("np")) continue;
                    if (overrides is not null && overrides.ContainsKey(tag.Name)) continue;
                    if (tag.IsNamed("rua"))
                    {
                        if (tag.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                            .Any(uri => !desiredRua.Contains(uri, StringComparer.OrdinalIgnoreCase))) return false;
                        continue;
                    }
                    var index = remaining.FindIndex(candidate => candidate.IsNamed(tag.Name) && candidate.Value == tag.Value);
                    if (index < 0) return false;
                    remaining.RemoveAt(index);
                }
            }
        }
        return true;
    }

    public static async Task<string> SaveAsync(DotMarcDbContext db, ClaimsPrincipal user, IAuthorizationService authorization,
        AuditActor actor, int domainId, string snapshot, DmarcTarget? target, bool pushRequired, CancellationToken cancellationToken = default,
        string? overridesJson = null)
    {
        if (!(await authorization.AuthorizeAsync(user, nameof(Permission.DomainsEdit)).ConfigureAwait(false)).Succeeded
            || !(await authorization.AuthorizeAsync(user, nameof(Permission.BaselinesManage)).ConfigureAwait(false)).Succeeded)
            throw new UnauthorizedAccessException();
        await using var transaction = await DomainBaselineReview.LockAsync(db, cancellationToken).ConfigureAwait(false);
        var domain = await db.Domains.AsNoTracking().WithBaselineExpectations().AsSplitQuery()
            .SingleOrDefaultAsync(candidate => candidate.Id == domainId, cancellationToken).ConfigureAwait(false);
        if (domain is null) throw new StaleBaselinePreviewException();
        if (!BaselineAccess.MayChangeDomain(user, domain.Groups.Select(group => group.Id).ToArray()))
            throw new UnauthorizedAccessException();
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken).ConfigureAwait(false);
        DomainBaselineReview.Check(snapshot, Snapshot(domain, settings));
        if (target is not null && (!Enum.IsDefined(target.Policy)
            || target.SubdomainPolicy is { } subdomain && !Enum.IsDefined(subdomain)))
            throw new ArgumentException("The selected DMARC target is invalid.");
        var overrides = DmarcRecordOverrides.ParseInput(DmarcRecordOverrides.Format(overridesJson));
        var previousOverrides = domain.DmarcRecordOverridesJson;
        domain.DmarcRecordOverridesJson = overrides;
        if (DmarcRecordOverrides.Resolve(domain).Conflicts.Count > 0)
            throw new InvalidOperationException("The inherited DMARC record overrides conflict. Resolve the conflicting tags first.");
        var changed = domain.DmarcTarget != target && !(target is not null && target.SubdomainPolicy == target.Policy
            && domain.DmarcTarget == target with { SubdomainPolicy = null }) || previousOverrides != overrides;
        await DmarcTargetService.SetDomainAsync(db, actor, domainId, target, cancellationToken).ConfigureAwait(false);
        var stored = await db.Domains.SingleAsync(candidate => candidate.Id == domainId, cancellationToken).ConfigureAwait(false);
        stored.DmarcRecordOverridesJson = overrides;
        if (changed || pushRequired)
        {
            stored.DmarcCheckedUtc = null;
            stored.DmarcCheckStatus = DmarcCheckStatus.NotChecked;
            stored.DmarcCheckDetail = null;
            if (pushRequired)
            {
                stored.DmarcAuthorizationCheckedUtc = null;
                stored.DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.NotChecked;
                stored.DmarcAuthorizationCheckDetail = null;
            }
        }
        var confirmation = new AuditChanges().Field("Intended DMARC target", null, DmarcTargetText.Stored(target))
            .Field("DMARC record overrides", DmarcRecordOverrides.Format(previousOverrides), DmarcRecordOverrides.Format(overrides));
        AuditLog.Record(db, actor, AuditActions.DmarcIntentConfirmed, AuditTarget.For(stored),
            $"Confirmed the DMARC target for {stored.Name}; DNS is not yet verified.", confirmation);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        domain.TargetDmarcPolicy = stored.TargetDmarcPolicy;
        domain.TargetDmarcSubdomainPolicy = stored.TargetDmarcSubdomainPolicy;
        domain.DmarcRecordOverridesJson = stored.DmarcRecordOverridesJson;
        var savedSnapshot = Snapshot(domain, settings);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return savedSnapshot;
    }
}
