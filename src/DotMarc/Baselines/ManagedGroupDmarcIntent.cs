using System.Security.Claims;
using System.Text.Json;
using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.DnsPush;
using DotMarc.Notifications;
using DotMarc.Reporting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Baselines;

public sealed record GroupDmarcDomainReview(
    int DomainId, string DomainName, string? Provider, EffectiveDmarcTarget? Previous, EffectiveDmarcTarget? Intended,
    string PreviousOverrides, string IntendedOverrides, DnsChangePlan? Plan, string? Detail);

public sealed record GroupDmarcReview(
    int GroupId, string GroupName, DmarcTarget? Target, string? OverridesJson, string Snapshot, DateTimeOffset ExpiresUtc,
    IReadOnlyList<GroupDmarcDomainReview> Domains);

/// <summary>Reviews a shared group target against every current member before saving it or creating provider batches.</summary>
public sealed class ManagedGroupDmarcIntent(
    DnsPushPlanner planner, IEnumerable<IDnsChangeBuilder> builders, IEnumerable<IDnsPushProvider> providers, TimeProvider clock)
{
    public async Task<GroupDmarcReview> ReviewAsync(DotMarcDbContext db, ClaimsPrincipal user, IAuthorizationService authorization,
        int groupId, DmarcTarget? target, CancellationToken cancellationToken = default, string? overridesJson = null)
    {
        await AuthorizeAsync(user, authorization, groupId).ConfigureAwait(false);
        Validate(target);
        overridesJson = DmarcRecordOverrides.ParseInput(DmarcRecordOverrides.Format(overridesJson));
        var (group, domains, settings) = await LoadAsync(db, groupId, cancellationToken).ConfigureAwait(false);
        var snapshot = DomainBaselineReview.GroupAssignment(group, domains, group.DomainBaseline, settings);
        var builder = builders.Find("dmarc") ?? throw new InvalidOperationException("The DMARC change builder is unavailable.");
        var reviews = new List<GroupDmarcDomainReview>();
        foreach (var domain in domains.OrderBy(domain => domain.Name, StringComparer.OrdinalIgnoreCase))
        {
            var previous = DmarcTargetResolver.Resolve(domain, settings);
            var previousOverrides = DescribeOverrides(DmarcRecordOverrides.Resolve(domain));
            var memberGroup = domain.Groups.Single(candidate => candidate.Id == groupId);
            SetTarget(memberGroup, target);
            memberGroup.DmarcRecordOverridesJson = overridesJson;
            var intended = DmarcTargetResolver.Resolve(domain, settings);
            var recordIntent = DmarcRecordOverrides.Resolve(domain);
            var intendedOverrides = DescribeOverrides(recordIntent);
            if (recordIntent.Conflicts.Count > 0)
            {
                reviews.Add(new(domain.Id, domain.Name, null, previous, intended, previousOverrides, intendedOverrides, null, "dmarc-override-conflict"));
                continue;
            }
            if (previous?.Source is DmarcTargetSource.Domain or DmarcTargetSource.DomainBaseline
                && previousOverrides == intendedOverrides)
            {
                reviews.Add(new(domain.Id, domain.Name, null, previous, intended, previousOverrides, intendedOverrides, null, "domain-override"));
                continue;
            }

            var provider = domain.DnsProvider.ToProviderKey();
            if (await providers.FindConfiguredAsync(provider, cancellationToken).ConfigureAwait(false) is null)
            {
                reviews.Add(new(domain.Id, domain.Name, null, previous, intended, previousOverrides, intendedOverrides, null, "provider-unavailable"));
                continue;
            }
            var planning = await planner.PlanAsync(domain, builder, provider!, null, cancellationToken,
                preserveDmarcDestinations: true, reviewTarget: new(intended)).ConfigureAwait(false);
            if (planning.Plan is { } plan && !ManagedDmarcIntent.PreservesUnrelatedValues(plan, recordIntent.Values))
                reviews.Add(new(domain.Id, domain.Name, provider, previous, intended, previousOverrides, intendedOverrides, null, "unmergeable"));
            else
                reviews.Add(new(domain.Id, domain.Name, provider, previous, intended, previousOverrides, intendedOverrides, planning.Plan, planning.Flag));
        }
        return new(group.Id, group.Name, target, overridesJson, snapshot, clock.GetUtcNow() + DnsPushBatchLimits.ReviewWindow, reviews);
    }

    public async Task<IReadOnlyList<Guid>> ConfirmAsync(DotMarcDbContext db, ClaimsPrincipal user, IAuthorizationService authorization,
        AuditActor actor, GroupDmarcReview review, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(user, authorization, review.GroupId).ConfigureAwait(false);
        Validate(review.Target);
        var owner = DashboardPreferencesStore.UserKeyOf(actor)
            ?? throw new DnsPushBatchException("A signed-in person is required to confirm a DNS review.");
        if (review.ExpiresUtc <= clock.GetUtcNow()) throw new DnsPushBatchException("This review has expired. Review the group again.");
        await using var transaction = await DomainBaselineReview.LockAsync(db, cancellationToken).ConfigureAwait(false);
        if (review.ExpiresUtc <= clock.GetUtcNow()) throw new DnsPushBatchException("This review has expired. Review the group again.");
        var (group, domains, settings) = await LoadAsync(db, review.GroupId, cancellationToken).ConfigureAwait(false);
        DomainBaselineReview.Check(review.Snapshot, DomainBaselineReview.GroupAssignment(group, domains, group.DomainBaseline, settings));
        await DmarcTargetService.SetGroupAsync(db, actor, group.Id, review.Target, cancellationToken).ConfigureAwait(false);
        var storedGroup = await db.Groups.SingleAsync(candidate => candidate.Id == group.Id, cancellationToken).ConfigureAwait(false);
        var oldOverrides = storedGroup.DmarcRecordOverridesJson;
        storedGroup.DmarcRecordOverridesJson = DmarcRecordOverrides.ParseInput(DmarcRecordOverrides.Format(review.OverridesJson));
        var byId = domains.ToDictionary(domain => domain.Id);
        var batchIds = new List<Guid>();
        foreach (var domain in domains)
        {
            var previous = DmarcTargetResolver.Resolve(domain, settings);
            var previousOverrides = DescribeOverrides(DmarcRecordOverrides.Resolve(domain));
            var memberGroup = domain.Groups.Single(candidate => candidate.Id == group.Id);
            SetTarget(memberGroup, storedGroup.DmarcTarget);
            memberGroup.DmarcRecordOverridesJson = storedGroup.DmarcRecordOverridesJson;
            var intended = DmarcTargetResolver.Resolve(domain, settings);
            if (previous?.Policy != intended?.Policy || previous?.SubdomainPolicy != intended?.SubdomainPolicy
                || previousOverrides != DescribeOverrides(DmarcRecordOverrides.Resolve(domain))
                || review.Domains.Single(row => row.DomainId == domain.Id).Plan is not null)
            {
                var storedDomain = await db.Domains.SingleAsync(candidate => candidate.Id == domain.Id, cancellationToken).ConfigureAwait(false);
                storedDomain.DmarcCheckedUtc = null;
                storedDomain.DmarcCheckStatus = DmarcCheckStatus.NotChecked;
                storedDomain.DmarcCheckDetail = null;
            }
        }
        foreach (var providerGroup in review.Domains.GroupBy(row => row.Provider ?? "manual"))
        {
            foreach (var chunk in providerGroup.Chunk(DnsPushBatchLimits.MaxDomains))
            {
                var batch = new DnsPushBatch
                {
                    Id = Guid.NewGuid(), StartedBy = owner, Provider = providerGroup.Key, Target = "dmarc",
                    ScopeGroupId = group.Id, Status = DnsPushBatchStatus.Planned, CreatedUtc = clock.GetUtcNow(), ExpiresUtc = review.ExpiresUtc
                };
                for (var index = 0; index < chunk.Length; index++)
                {
                    var item = chunk[index];
                    var row = new DnsPushBatchDomain { DomainId = item.DomainId, DomainName = item.DomainName, Position = index };
                    if (item.Plan is { } plan)
                    {
                        var dnsReview = DnsPushReview.From(plan) with
                        {
                            IntentSnapshot = ManagedDmarcIntent.Snapshot(byId[item.DomainId], settings),
                            Notes = [.. plan.Notes, $"Confirmed group {group.Name} target: {DmarcTargetText.Stored(storedGroup.DmarcTarget)}. DNS remains unverified until checked."]
                        };
                        row.ReviewJson = JsonSerializer.Serialize(dnsReview);
                        row.Status = dnsReview.NothingToChange ? DnsPushBatchDomainStatus.NothingToChange : DnsPushBatchDomainStatus.Planned;
                        row.PlanFingerprint = DnsPlanFingerprint.Of(plan.Changes);
                        row.Included = row.Status == DnsPushBatchDomainStatus.Planned && dnsReview.LostDelegations.Count == 0;
                    }
                    else
                    {
                        row.Status = DnsPushBatchDomainStatus.Refused;
                        row.Detail = item.Detail;
                    }
                    batch.Domains.Add(row);
                }
                db.DnsPushBatches.Add(batch);
                batchIds.Add(batch.Id);
            }
        }
        AuditLog.Record(db, actor, AuditActions.DmarcIntentConfirmed, AuditTarget.For(storedGroup),
            $"Confirmed the DMARC target for group {storedGroup.Name}; DNS is not yet verified.",
            new AuditChanges().Field("Intended DMARC target", null, DmarcTargetText.Stored(storedGroup.DmarcTarget))
                .Field("DMARC record overrides", DmarcRecordOverrides.Format(oldOverrides), DmarcRecordOverrides.Format(storedGroup.DmarcRecordOverridesJson)));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return batchIds;
    }

    private static async Task AuthorizeAsync(ClaimsPrincipal user, IAuthorizationService authorization, int groupId)
    {
        if (!await BaselineAccess.MayChangeGroupAsync(user, authorization, groupId).ConfigureAwait(false)
            || !(await authorization.AuthorizeAsync(user, nameof(Permission.DomainsEdit)).ConfigureAwait(false)).Succeeded)
            throw new UnauthorizedAccessException();
    }

    private static void Validate(DmarcTarget? target)
    {
        if (target is not null && (!Enum.IsDefined(target.Policy)
            || target.SubdomainPolicy is { } subdomain && !Enum.IsDefined(subdomain)))
            throw new ArgumentException("The selected DMARC target is invalid.");
    }

    private static void SetTarget(Group group, DmarcTarget? target)
    {
        group.TargetDmarcPolicy = target?.Policy;
        group.TargetDmarcSubdomainPolicy = target?.SubdomainPolicy == target?.Policy ? null : target?.SubdomainPolicy;
    }

    private static string DescribeOverrides(ResolvedDmarcOverrides overrides) =>
        string.Join("; ", overrides.Values.Select(pair => pair.Value is null ? $"-{pair.Key}" : $"{pair.Key}={pair.Value}")
            .Concat(overrides.Conflicts.Select(name => $"{name}: conflict")));

    private static async Task<(Group Group, List<Domain> Domains, DnsRecordSettings Settings)> LoadAsync(
        DotMarcDbContext db, int groupId, CancellationToken cancellationToken)
    {
        var group = await db.Groups.AsNoTracking().Include(candidate => candidate.DomainBaseline)
            .SingleOrDefaultAsync(candidate => candidate.Id == groupId, cancellationToken).ConfigureAwait(false)
            ?? throw new StaleBaselinePreviewException();
        var domains = await db.Domains.AsNoTracking().WithBaselineExpectations().AsSplitQuery()
            .Where(domain => domain.Groups.Any(candidate => candidate.Id == groupId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken).ConfigureAwait(false);
        return (group, domains, settings);
    }
}
