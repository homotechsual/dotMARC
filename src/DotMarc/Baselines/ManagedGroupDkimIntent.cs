using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.DnsPush;
using DotMarc.Notifications;
using DotMarc.Reporting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Baselines;

public sealed record GroupDkimDomainReview(int DomainId, string DomainName, string? Provider,
    IReadOnlyList<string> Previous, IReadOnlyList<string> Intended, IReadOnlyList<string> Records,
    IReadOnlyList<DkimRecordInput> RecordInputs, IReadOnlyList<string> MissingRecords, DnsChangePlan? Plan, string? Detail);

public sealed record GroupDkimReview(int GroupId, string GroupName, IReadOnlyList<string> Selectors,
    string Snapshot, DateTimeOffset ExpiresUtc, IReadOnlyList<GroupDkimDomainReview> Domains,
    IReadOnlyDictionary<int, IReadOnlyList<DkimRecordInput>> RecordDrafts);

public sealed class ManagedGroupDkimIntent(
    DnsPushPlanner planner, IEnumerable<IDnsChangeBuilder> builders, IEnumerable<IDnsPushProvider> providers, TimeProvider clock)
{
    public async Task<GroupDkimReview> ReviewAsync(DotMarcDbContext db, ClaimsPrincipal user, IAuthorizationService authorization,
        int groupId, IReadOnlyList<string> selectors, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<int, IReadOnlyList<DkimRecordInput>>? recordDrafts = null)
    {
        await AuthorizeAsync(user, authorization, groupId).ConfigureAwait(false);
        var (group, domains, settings) = await LoadAsync(db, groupId, cancellationToken).ConfigureAwait(false);
        ManagedDkimIntent.ApplyDraft(new Domain { Name = "example.invalid" }, selectors, []);
        var snapshot = Snapshot(group, domains, settings);
        recordDrafts ??= new Dictionary<int, IReadOnlyList<DkimRecordInput>>();
        if (recordDrafts.Keys.Except(domains.Select(domain => domain.Id)).Any())
            throw new StaleBaselinePreviewException();
        var builder = builders.Find("dkim") ?? throw new InvalidOperationException("The DKIM change builder is unavailable.");
        var reviews = new List<GroupDkimDomainReview>();
        foreach (var domain in domains.OrderBy(domain => domain.Name, StringComparer.OrdinalIgnoreCase))
        {
            ManagedDkimIntent.ApplyDraft(new Domain { Name = domain.Name }, selectors, []);
            var previous = DkimSelectorResolver.Resolve(domain).ToList();
            domain.Groups.Single(candidate => candidate.Id == groupId).DkimSelectors = selectors.ToList();
            var intended = DkimSelectorResolver.Resolve(domain).ToList();
            if (recordDrafts.TryGetValue(domain.Id, out var draft))
            {
                if (DkimSelectorResolver.HasDomainOverride(domain))
                    throw new InvalidOperationException("A domain with its own selectors cannot be edited in a group review.");
                ApplyRecordDraft(domain, intended, draft);
            }
            var records = domain.DkimRecords.Where(record => intended.Contains(record.Selector, StringComparer.OrdinalIgnoreCase)).ToList();
            var descriptions = records.Select(record => $"{record.Selector}: {DkimRecordValue.Describe(record)}").ToList();
            var inputs = records.Select(record => new DkimRecordInput(record.Selector, record.RecordType, record.Value)).ToList();
            var missing = intended.Where(selector => records.All(record => !string.Equals(record.Selector, selector, StringComparison.OrdinalIgnoreCase))).ToList();
            if (DkimSelectorResolver.HasDomainOverride(domain))
            {
                reviews.Add(new(domain.Id, domain.Name, null, previous, intended, descriptions, inputs, missing, null, "dkim-domain-override"));
                continue;
            }
            if (!ManagedDkimIntent.MayPush(domain))
            {
                reviews.Add(new(domain.Id, domain.Name, null, previous, intended, descriptions, inputs, missing, null, "dkim-sending"));
                continue;
            }
            if (missing.Count > 0)
            {
                reviews.Add(new(domain.Id, domain.Name, null, previous, intended, descriptions, inputs, missing, null, "dkim-incomplete"));
                continue;
            }
            var provider = domain.DnsProvider.ToProviderKey();
            if (await providers.FindConfiguredAsync(provider, cancellationToken).ConfigureAwait(false) is null)
            {
                reviews.Add(new(domain.Id, domain.Name, null, previous, intended, descriptions, inputs, missing, null, "provider-unavailable"));
                continue;
            }
            var planning = await planner.PlanAsync(domain, builder, provider!, null, cancellationToken).ConfigureAwait(false);
            var plan = planning.Flag == "nothing-to-push" ? new DnsChangePlan([], null) : planning.Plan;
            reviews.Add(new(domain.Id, domain.Name, provider, previous, intended, descriptions, inputs, missing, plan, plan is null ? planning.Flag : null));
        }
        return new(group.Id, group.Name, selectors.ToList(), snapshot, clock.GetUtcNow() + DnsPushBatchLimits.ReviewWindow, reviews,
            recordDrafts.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<DkimRecordInput>)pair.Value.ToList()));
    }

    public async Task<IReadOnlyList<Guid>> ConfirmAsync(DotMarcDbContext db, ClaimsPrincipal user, IAuthorizationService authorization,
        AuditActor actor, GroupDkimReview review, CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(user, authorization, review.GroupId).ConfigureAwait(false);
        var owner = DashboardPreferencesStore.UserKeyOf(actor)
            ?? throw new DnsPushBatchException("A signed-in person is required to confirm a DNS review.");
        if (review.ExpiresUtc <= clock.GetUtcNow()) throw new DnsPushBatchException("This review has expired. Review the group again.");
        await using var transaction = await DomainBaselineReview.LockAsync(db, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "DomainDkimRecords" IN SHARE ROW EXCLUSIVE MODE""", cancellationToken).ConfigureAwait(false);
        if (review.ExpiresUtc <= clock.GetUtcNow()) throw new DnsPushBatchException("This review has expired. Review the group again.");
        var (group, domains, settings) = await LoadAsync(db, review.GroupId, cancellationToken).ConfigureAwait(false);
        DomainBaselineReview.Check(review.Snapshot, Snapshot(group, domains, settings));
        var storedGroup = await db.Groups.SingleAsync(candidate => candidate.Id == group.Id, cancellationToken).ConfigureAwait(false);
        var changes = new AuditChanges().Set("Intended DKIM selectors", storedGroup.DkimSelectors, review.Selectors);
        storedGroup.DkimSelectors = review.Selectors.ToList();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var domain in domains)
        {
            var previous = DkimSelectorResolver.Resolve(domain).ToHashSet(StringComparer.OrdinalIgnoreCase);
            domain.Groups.Single(candidate => candidate.Id == group.Id).DkimSelectors = review.Selectors.ToList();
            var row = review.Domains.Single(candidate => candidate.DomainId == domain.Id);
            if (review.RecordDrafts.TryGetValue(domain.Id, out var draft))
            {
                if (DkimSelectorResolver.HasDomainOverride(domain)) throw new StaleBaselinePreviewException();
                ApplyRecordDraft(domain, DkimSelectorResolver.Resolve(domain), draft);
                await DomainManagementService.SetDkimRecordsAsync(db, actor, domain.Id, draft, cancellationToken).ConfigureAwait(false);
            }
            if (!previous.SetEquals(DkimSelectorResolver.Resolve(domain)) || row.Plan is { Changes.Count: > 0 })
            {
                var storedDomain = await db.Domains.SingleAsync(candidate => candidate.Id == domain.Id, cancellationToken).ConfigureAwait(false);
                ManagedDkimIntent.Invalidate(storedDomain);
            }
        }
        var byId = domains.ToDictionary(domain => domain.Id);
        var batchIds = new List<Guid>();
        foreach (var providerGroup in review.Domains.GroupBy(row => row.Provider ?? "manual"))
        {
            foreach (var chunk in providerGroup.Chunk(DnsPushBatchLimits.MaxDomains))
            {
                var batch = new DnsPushBatch
                {
                    Id = Guid.NewGuid(), StartedBy = owner, Provider = providerGroup.Key, Target = "dkim",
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
                            IntentSnapshot = ManagedDkimIntent.Snapshot(byId[item.DomainId]),
                            Notes = [.. plan.Notes, $"Confirmed group {group.Name} selectors: {string.Join(", ", item.Intended)}. DNS remains unverified until checked."]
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
        AuditLog.Record(db, actor, AuditActions.DkimIntentConfirmed, AuditTarget.For(storedGroup),
            $"Confirmed DKIM selectors for group {storedGroup.Name}; DNS is not yet verified.", changes);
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

    private static void ApplyRecordDraft(Domain domain, IReadOnlyList<string> selectors, IReadOnlyList<DkimRecordInput> draft)
    {
        var untouched = domain.DkimRecords.Where(record => !selectors.Contains(record.Selector, StringComparer.OrdinalIgnoreCase)).ToList();
        var staged = new Domain { Name = domain.Name, Groups = domain.Groups };
        ManagedDkimIntent.ApplyDraft(staged, selectors, draft, inherit: true);
        domain.DkimRecords = [.. untouched, .. staged.DkimRecords];
    }

    private static string Snapshot(Group group, List<Domain> domains, DnsRecordSettings settings) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Baseline = DomainBaselineReview.GroupAssignment(group, domains, group.DomainBaseline, settings),
            Domains = domains.OrderBy(domain => domain.Id).Select(ManagedDkimIntent.Snapshot).ToArray()
        })));

    private static async Task<(Group Group, List<Domain> Domains, DnsRecordSettings Settings)> LoadAsync(
        DotMarcDbContext db, int groupId, CancellationToken cancellationToken)
    {
        var group = await db.Groups.AsNoTracking().Include(candidate => candidate.DomainBaseline)
            .SingleOrDefaultAsync(candidate => candidate.Id == groupId, cancellationToken).ConfigureAwait(false)
            ?? throw new StaleBaselinePreviewException();
        var domains = await db.Domains.AsNoTracking().Include(domain => domain.DkimRecords).WithBaselineExpectations().AsSplitQuery()
            .Where(domain => domain.Groups.Any(candidate => candidate.Id == groupId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var settings = await db.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken).ConfigureAwait(false);
        return (group, domains, settings);
    }
}
