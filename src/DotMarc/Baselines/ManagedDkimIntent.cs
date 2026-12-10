using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.Dns;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Baselines;

/// <summary>Stages per-domain selector and record expectations without changing a shared baseline.</summary>
public static class ManagedDkimIntent
{
    public static string Snapshot(Domain domain) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
    {
        domain.Id, domain.Name, domain.DkimSelectors, domain.DkimSelectorsOverride,
        EffectiveSelectors = DkimSelectorResolver.Resolve(domain),
        Records = domain.DkimRecords.OrderBy(record => record.Selector, StringComparer.OrdinalIgnoreCase)
            .Select(record => new { record.Selector, record.RecordType, record.Value }).ToArray()
    })));

    public static void ApplyDraft(Domain domain, IReadOnlyList<string> selectors, IReadOnlyList<DkimRecordInput> records, bool inherit = false)
    {
        if (inherit && !DkimSelectorResolver.FromGroups(domain).SequenceEqual(selectors, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("The inherited DKIM selectors changed. Review them again.");
        if (selectors.Any(selector => string.IsNullOrWhiteSpace(selector)
            || $"{selector}._domainkey.{domain.Name}".Length > 253
            || selector.Split('.').Any(label => label.Length is < 1 or > 63
                || label.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))))
            throw new ArgumentException("Each selector must contain valid DNS labels.");
        if (selectors.Distinct(StringComparer.OrdinalIgnoreCase).Count() != selectors.Count)
            throw new ArgumentException("A selector can only be listed once.");
        if (records.Select(record => record.Selector).Distinct(StringComparer.OrdinalIgnoreCase).Count() != records.Count
            || records.Any(record => !selectors.Contains(record.Selector, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Each record must belong to one configured selector.");

        var staged = new List<DomainDkimRecord>();
        foreach (var record in records.Where(record => !string.IsNullOrWhiteSpace(record.Value)))
        {
            if (!Enum.IsDefined(record.Type)) throw new ArgumentException($"{record.Selector}: unknown record type.");
            var value = DkimRecordValue.Normalize(record.Type, record.Value);
            if (DkimRecordValue.Validate(record.Type, value) is { } problem)
                throw new ArgumentException($"{record.Selector}: {problem}");
            staged.Add(new DomainDkimRecord { Selector = selectors.First(selector => string.Equals(selector, record.Selector, StringComparison.OrdinalIgnoreCase)), RecordType = record.Type, Value = value });
        }
        domain.DkimSelectors = inherit ? [] : selectors.ToList();
        domain.DkimSelectorsOverride = !inherit;
        domain.DkimRecords = staged;
    }

    public static async Task<string> SaveAsync(DotMarcDbContext db, ClaimsPrincipal user, IAuthorizationService authorization,
        AuditActor actor, int domainId, string snapshot, IReadOnlyList<string> selectors, IReadOnlyList<DkimRecordInput> records,
        bool pushRequired, CancellationToken cancellationToken = default, bool inherit = false)
    {
        if (!(await authorization.AuthorizeAsync(user, nameof(Permission.DomainsEdit)).ConfigureAwait(false)).Succeeded)
            throw new UnauthorizedAccessException();
        await using var transaction = await DomainBaselineReview.LockAsync(db, cancellationToken).ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("""LOCK TABLE "DomainDkimRecords" IN SHARE ROW EXCLUSIVE MODE""", cancellationToken).ConfigureAwait(false);
        var domain = await db.Domains.AsNoTracking().Include(candidate => candidate.DkimRecords).WithBaselineExpectations()
            .AsSplitQuery().SingleOrDefaultAsync(candidate => candidate.Id == domainId, cancellationToken).ConfigureAwait(false);
        if (domain is null) throw new StaleBaselinePreviewException();
        if (!BaselineAccess.MayChangeDomain(user, domain.Groups.Select(group => group.Id).ToArray()))
            throw new UnauthorizedAccessException();
        if (!MayPush(domain))
            throw new InvalidOperationException("The domain does not have an unambiguous sending expectation.");
        DomainBaselineReview.Check(snapshot, Snapshot(domain));
        ApplyDraft(domain, selectors, records, inherit);
        await DomainManagementService.SetDkimSelectorsAsync(db, actor, domainId, selectors.ToList(), cancellationToken, inherit).ConfigureAwait(false);
        await DomainManagementService.SetDkimRecordsAsync(db, actor, domainId, records, cancellationToken).ConfigureAwait(false);
        var stored = await db.Domains.Include(candidate => candidate.Groups)
            .SingleAsync(candidate => candidate.Id == domainId, cancellationToken).ConfigureAwait(false);
        if (pushRequired)
            Invalidate(stored);
        RecordConfirmation(db, actor, stored);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        var savedSnapshot = Snapshot(stored);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return savedSnapshot;
    }

    public static bool MayPush(Domain domain) =>
        !DomainBaselineResolver.Resolve(domain).SendingProhibited.Conflict && !DomainBaselineResolver.OperationalSending(domain);

    public static void Invalidate(Domain domain)
    {
        domain.DkimCheckedUtc = null;
        domain.DkimCheckFailedUtc = null;
        domain.DkimCheckStatus = DkimCheckStatus.NotConfigured;
        domain.DkimCheckDetail = null;
    }

    public static void RecordConfirmation(DotMarcDbContext db, AuditActor actor, Domain domain)
    {
        var confirmation = new AuditChanges().Set("Intended DKIM selectors", [], DkimSelectorResolver.Resolve(domain));
        foreach (var record in domain.DkimRecords)
            confirmation.Field($"Intended DKIM {record.Selector}", null, DkimRecordValue.Describe(record));
        AuditLog.Record(db, actor, AuditActions.DkimIntentConfirmed, AuditTarget.For(domain),
            $"Confirmed DKIM expectations for {domain.Name}; DNS is not yet verified.", confirmation);
    }
}
