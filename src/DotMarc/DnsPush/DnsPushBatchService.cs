using DotMarc.Audit;
using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.Notifications;
using DotMarc.Reporting;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace DotMarc.DnsPush;

/// <summary>Makes a batch of DNS pushes and reviews it: works out, for each domain, what pushing the record would change, and stores that so
/// the person can look at it, untick domains, and then sign in once to push them all. Creating or changing a batch changes nothing in DNS.
/// Whether the person may push the target at all is checked by the endpoint that calls this, not here.</summary>
public sealed class DnsPushBatchService(
    DnsPushPlanner planner, IEnumerable<IDnsChangeBuilder> changeBuilders, IEnumerable<IDnsPushProvider> pushProviders, TimeProvider? timeProvider = null)
{
    /// <summary>DKIM uses each domain's own stored records; SPF is edited per domain and dmarc-auth writes into another zone.</summary>
    public static readonly IReadOnlyList<string> BulkTargets = ["dmarc", "dkim", "tlsrpt", "mta-sts"];

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public static async Task<DnsPushBatch> GetAsync(DotMarcDbContext context, AuditActor actor, Guid batchId, CancellationToken cancellationToken = default)
    {
        var owner = DashboardPreferencesStore.UserKeyOf(actor);
        return owner is not null
            ? await context.DnsPushBatches.AsNoTracking().Include(batch => batch.Domains)
                .SingleOrDefaultAsync(batch => batch.Id == batchId && batch.StartedBy == owner, cancellationToken).ConfigureAwait(false)
                ?? throw new DnsPushBatchException("That DNS batch is unavailable or belongs to another person.")
            : throw new DnsPushBatchException("That DNS batch is unavailable or belongs to another person.");
    }

    public async Task<DnsPushBatch> CreateAsync(
        DotMarcDbContext context, AuditActor actor, string provider, string target, IReadOnlyList<int> domainIds, CancellationToken cancellationToken = default,
        int? scopeGroupId = null)
    {
        // The person's key is the same one the Dashboard preferences use: the Entra object id, else the email. An API key has neither.
        var owner = DashboardPreferencesStore.UserKeyOf(actor)
            ?? throw new DnsPushBatchException("A batch of DNS pushes has to be started by a signed-in person, not by an API key.");

        var distinctIds = domainIds.Distinct().ToList();
        if (distinctIds.Count == 0)
        {
            throw new DnsPushBatchException("Choose at least one domain.");
        }

        if (distinctIds.Count > DnsPushBatchLimits.MaxDomains)
        {
            throw new DnsPushBatchException($"A batch can have at most {DnsPushBatchLimits.MaxDomains} domains, and this one has {distinctIds.Count}. Split it into smaller batches.");
        }

        if (!BulkTargets.Contains(target, StringComparer.Ordinal) || changeBuilders.Find(target) is not { } builder)
        {
            throw new DnsPushBatchException($"Only {string.Join(", ", BulkTargets)} can be pushed to several domains at once.");
        }

        if (!pushProviders.Any(candidate => string.Equals(candidate.ProviderKey, provider, StringComparison.OrdinalIgnoreCase)))
        {
            throw new DnsPushBatchException($"'{provider}' is not a DNS provider dotMARC can push to.");
        }

        var domainQuery = context.Domains.AsNoTracking().Include(domain => domain.DkimRecords).AsQueryable();
        var managedDmarc = target == "dmarc" && scopeGroupId is not null;
        if (target is "dkim" or "dmarc") domainQuery = domainQuery.WithBaselineExpectations().AsSplitQuery();
        var domains = (await domainQuery
                .Where(domain => distinctIds.Contains(domain.Id))
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToDictionary(domain => domain.Id);

        var now = _timeProvider.GetUtcNow();
        var settings = target == "dmarc" && managedDmarc
            ? await context.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken).ConfigureAwait(false) : null;
        var batch = new DnsPushBatch
        {
            Id = Guid.NewGuid(), StartedBy = owner, Provider = provider.ToLowerInvariant(), Target = target, ScopeGroupId = scopeGroupId, Status = DnsPushBatchStatus.Planned,
            CreatedUtc = now, ExpiresUtc = now + DnsPushBatchLimits.ReviewWindow
        };

        for (var position = 0; position < distinctIds.Count; position++)
        {
            var domainId = distinctIds[position];
            if (!domains.TryGetValue(domainId, out var domain))
                batch.Domains.Add(new DnsPushBatchDomain { DomainId = domainId, Position = position, Status = DnsPushBatchDomainStatus.Refused, Detail = "not-found" });
            else if (scopeGroupId is not null && domain.Groups.All(group => group.Id != scopeGroupId))
                batch.Domains.Add(new DnsPushBatchDomain { DomainId = domainId, DomainName = domain.Name, Position = position,
                    Status = DnsPushBatchDomainStatus.Refused, Detail = "group-membership-changed" });
            else if (scopeGroupId is not null && target == "dkim" && DkimSelectorResolver.HasDomainOverride(domain))
                batch.Domains.Add(new DnsPushBatchDomain { DomainId = domainId, DomainName = domain.Name, Position = position,
                    Status = DnsPushBatchDomainStatus.Refused, Detail = "dkim-domain-override" });
            else
                batch.Domains.Add(await ReviewAsync(planner, domain, builder, batch.Provider, position, settings, cancellationToken,
                    requireAllDkimRecords: target == "dkim" && scopeGroupId is not null).ConfigureAwait(false));
        }

        context.DnsPushBatches.Add(batch);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return batch;
    }

    private static async Task<DnsPushBatchDomain> ReviewAsync(
        DnsPushPlanner planner, Domain domain, IDnsChangeBuilder builder, string provider, int position, DnsRecordSettings? settings, CancellationToken cancellationToken,
        bool requireAllDkimRecords = false)
    {
        var row = new DnsPushBatchDomain { DomainId = domain.Id, DomainName = domain.Name, Position = position };
        if (builder.Target == "dkim" && !ManagedDkimIntent.MayPush(domain))
        {
            row.Status = DnsPushBatchDomainStatus.Refused;
            row.Detail = "dkim-sending";
            return row;
        }
        if (requireAllDkimRecords && DkimSelectorResolver.Resolve(domain).Any(selector =>
            domain.DkimRecords.All(record => !string.Equals(record.Selector, selector, StringComparison.OrdinalIgnoreCase))))
        {
            row.Status = DnsPushBatchDomainStatus.Refused;
            row.Detail = "dkim-incomplete";
            return row;
        }
        var planning = await planner.PlanAsync(domain, builder, provider, payload: null, cancellationToken,
            preserveDmarcDestinations: settings is not null).ConfigureAwait(false);
        if (planning.Flag == "nothing-to-push" && builder.Target == "dkim")
        {
            row.Status = DnsPushBatchDomainStatus.NothingToChange;
        }
        else if (planning.Flag is not null)
        {
            row.Status = DnsPushBatchDomainStatus.Refused;
            row.Detail = planning.Flag;
        }
        else if (settings is not null && !ManagedDmarcIntent.PreservesUnrelatedValues(planning.Plan!, DmarcRecordOverrides.Resolve(domain).Values))
        {
            row.Status = DnsPushBatchDomainStatus.Refused;
            row.Detail = "unmergeable";
        }
        else if (DnsPushReview.From(planning.Plan!).NothingToChange)
        {
            row.Status = DnsPushBatchDomainStatus.NothingToChange;
        }
        else
        {
            row.Status = DnsPushBatchDomainStatus.Planned;
            row.PlanFingerprint = DnsPlanFingerprint.Of(planning.Plan!.Changes);
            var review = DnsPushReview.From(planning.Plan);
            if (builder.Target == "dkim")
                review = review with
                {
                    IntentSnapshot = ManagedDkimIntent.Snapshot(domain),
                    Notes = [
                        $"Expected selectors: {string.Join(", ", DkimSelectorResolver.Resolve(domain))}.",
                        .. domain.DkimRecords.Select(record => $"Expected {record.Selector}: {DkimRecordValue.Describe(record)}."),
                        "Confirmation keeps these domain-specific expectations and marks DNS unverified until checked."
                    ]
                };
            else if (settings is not null)
                review = review with
                {
                    IntentSnapshot = ManagedDmarcIntent.Snapshot(domain, settings),
                    Notes = [.. review.Notes, $"Current effective DMARC target: {(DmarcTargetResolver.Resolve(domain, settings) is { } target ? DmarcTargetText.Policy(target) : "not set")}. DNS remains unverified until checked."]
                };
            row.ReviewJson = JsonSerializer.Serialize(review);
            row.Included = review.LostDelegations.Count == 0;
        }

        return row;
    }

    /// <summary>Chooses which of the batch's Planned domains will be pushed: exactly the ones named. Only the person who started the batch can, and
    /// only while it is still Planned and inside its review window.</summary>
    public async Task SetIncludedAsync(
        DotMarcDbContext context, AuditActor actor, Guid batchId, IReadOnlyList<int> includedDomainIds, CancellationToken cancellationToken = default)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // Serialize selection changes with the callback's claim, including edits from another tab.
        var owner = DashboardPreferencesStore.UserKeyOf(actor);
        await context.DnsPushBatches.Where(candidate => candidate.Id == batchId && candidate.StartedBy == owner)
            .ExecuteUpdateAsync(setters => setters.SetProperty(candidate => candidate.Status, candidate => candidate.Status), cancellationToken).ConfigureAwait(false);
        var batch = await context.DnsPushBatches.AsNoTracking().Include(candidate => candidate.Domains).SingleOrDefaultAsync(candidate => candidate.Id == batchId, cancellationToken).ConfigureAwait(false)
            ?? throw new DnsPushBatchException("That batch doesn't exist any more.");

        if (DashboardPreferencesStore.UserKeyOf(actor) != batch.StartedBy)
        {
            throw new DnsPushBatchException("That batch was started by someone else.");
        }

        if (batch.Status != DnsPushBatchStatus.Planned)
        {
            throw new DnsPushBatchException("That batch has already been run, so it can't be changed.");
        }

        if (batch.ExpiresUtc <= _timeProvider.GetUtcNow())
        {
            throw new DnsPushBatchException("This review has expired. Start a new batch.");
        }

        var chosen = includedDomainIds.ToHashSet();
        foreach (var domainId in chosen)
        {
            if (batch.Domains.FirstOrDefault(row => row.DomainId == domainId) is not { Status: DnsPushBatchDomainStatus.Planned })
            {
                throw new DnsPushBatchException("Only a domain with changes to push can be included.");
            }
        }

        if (batch.Target == "dkim")
        {
            await context.Database.ExecuteSqlRawAsync("""
                LOCK TABLE "DomainBaselines", "Domains", "Groups", "DomainGroup", "DnsRecordSettings"
                IN SHARE ROW EXCLUSIVE MODE
                """, cancellationToken).ConfigureAwait(false);
            await context.Database.ExecuteSqlRawAsync("""LOCK TABLE "DomainDkimRecords" IN SHARE ROW EXCLUSIVE MODE""", cancellationToken).ConfigureAwait(false);
            var domains = await context.Domains.Include(domain => domain.DkimRecords).WithBaselineExpectations().AsSplitQuery()
                .Where(domain => chosen.Contains(domain.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
            if (domains.Count != chosen.Count) throw new DnsPushBatchException("A selected domain no longer exists. Create a fresh review.");
            foreach (var domain in domains)
            {
                var row = batch.Domains.Single(candidate => candidate.DomainId == domain.Id);
                DnsPushReview? review;
                try { review = row.ReviewJson is null ? null : JsonSerializer.Deserialize<DnsPushReview>(row.ReviewJson); }
                catch (JsonException) { throw new DnsPushBatchException("The saved DKIM review is invalid. Create a fresh review."); }
                if (batch.ScopeGroupId is not null && (domain.Groups.All(group => group.Id != batch.ScopeGroupId)
                        || DkimSelectorResolver.HasDomainOverride(domain))
                    || !ManagedDkimIntent.MayPush(domain) || review?.IntentSnapshot != ManagedDkimIntent.Snapshot(domain))
                    throw new DnsPushBatchException("A domain's DKIM expectations or sending setting changed. Create a fresh review.");
                ManagedDkimIntent.Invalidate(domain);
                ManagedDkimIntent.RecordConfirmation(context, actor, domain);
            }
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (batch.Target == "dmarc" && batch.ScopeGroupId is not null)
        {
            var reviewed = new Dictionary<int, DnsPushReview>();
            foreach (var row in batch.Domains.Where(row => chosen.Contains(row.DomainId)))
            {
                try
                {
                    if (row.ReviewJson is null || JsonSerializer.Deserialize<DnsPushReview>(row.ReviewJson) is not { IntentSnapshot: not null } review)
                        throw new DnsPushBatchException("The saved DMARC review is invalid. Create a fresh review.");
                    reviewed.Add(row.DomainId, review);
                }
                catch (JsonException) { throw new DnsPushBatchException("The saved DMARC review is invalid. Create a fresh review."); }
            }
            if (reviewed.Count > 0)
            {
                await context.Database.ExecuteSqlRawAsync("""
                    LOCK TABLE "DomainBaselines", "Domains", "Groups", "DomainGroup", "DnsRecordSettings"
                    IN SHARE ROW EXCLUSIVE MODE
                    """, cancellationToken).ConfigureAwait(false);
                var ids = reviewed.Keys.ToArray();
                var domains = await context.Domains.WithBaselineExpectations().AsSplitQuery()
                    .Where(domain => ids.Contains(domain.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
                var settings = await context.DnsRecordSettings.AsNoTracking().SingleAsync(cancellationToken).ConfigureAwait(false);
                if (domains.Count != ids.Length || domains.Any(domain => domain.Groups.All(group => group.Id != batch.ScopeGroupId)
                    || reviewed[domain.Id].IntentSnapshot != ManagedDmarcIntent.Snapshot(domain, settings)))
                    throw new DnsPushBatchException("A domain's DMARC expectations changed. Create a fresh review.");
                foreach (var domain in domains)
                {
                    domain.DmarcCheckedUtc = null;
                    domain.DmarcCheckStatus = DmarcCheckStatus.NotChecked;
                    domain.DmarcCheckDetail = null;
                    domain.DmarcAuthorizationCheckedUtc = null;
                    domain.DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.NotChecked;
                    domain.DmarcAuthorizationCheckDetail = null;
                }
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        await context.DnsPushBatchDomains.Where(row => row.BatchId == batchId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Included,
                row => row.Status == DnsPushBatchDomainStatus.Planned && chosen.Contains(row.DomainId)), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
