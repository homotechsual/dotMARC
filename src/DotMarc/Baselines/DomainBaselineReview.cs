using System.Security.Cryptography;
using System.Text.Json;
using DotMarc.Data;
using DotMarc.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DotMarc.Baselines;

public sealed class StaleBaselinePreviewException() : Exception(MessageText)
{
    public const string MessageText = "The baseline preview is out of date. Refresh and review the impact again.";
}

/// <summary>Signatures bind the reviewed operation to the exact inputs used by the preview.</summary>
public static class DomainBaselineReview
{
    private static object? Baseline(DomainBaseline? b) => b is null ? null : new
    {
        b.Id, b.Name, b.SystemIntentProfile, b.NeedsRecommendationReview, b.SendingProhibited, b.ReceivingProhibited,
        b.RequireDmarcReporting, b.ExpectRegularReports, b.TargetDmarcPolicy, b.TargetDmarcSubdomainPolicy
    };

    private static object Group(Group g) => new
    {
        g.Id, g.Name, g.IntentProfile, g.DomainBaselineId, Baseline = Baseline(g.DomainBaseline),
        g.TargetDmarcPolicy, g.TargetDmarcSubdomainPolicy, g.DkimSelectors, g.DmarcRecordOverridesJson
    };

    private static object Domain(Domain d) => new
    {
        d.Id, d.Name, d.IsMonitored, d.IntentProfile, d.DomainBaselineId,
        Baseline = Baseline(d.DomainBaseline), d.SendingProhibited, d.ReceivingProhibited,
        d.RequireDmarcReporting, d.SendingProhibitedOverride, d.ReceivingProhibitedOverride,
        d.RequireDmarcReportingOverride, d.ExpectRegularReportsOverride, d.TargetDmarcPolicy,
        d.TargetDmarcSubdomainPolicy, d.DmarcRecordOverridesJson, Groups = d.Groups.OrderBy(g => g.Id).Select(Group).ToArray()
    };

    private static object Settings(DnsRecordSettings s) => new { s.TargetDmarcPolicy, s.TargetDmarcSubdomainPolicy };
    private static string Hash(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public static string Definition(DomainBaseline? baseline, DomainBaselineInput input, IEnumerable<Domain> domains, DnsRecordSettings settings) =>
        Hash(new { Kind = "definition", Baseline = Baseline(baseline), Input = input,
            Domains = domains.OrderBy(d => d.Id).Select(Domain).ToArray(), Settings = Settings(settings) });

    public static string Assignment(Domain domain, DomainBaseline? selected, DomainBaselineOverrides overrides, DnsRecordSettings settings) =>
        Hash(new { Kind = "domain", Domain = Domain(domain), Selected = Baseline(selected), Overrides = overrides, Settings = Settings(settings) });

    public static string MailExpectations(Domain domain, DomainMailExpectations expectations, DnsRecordSettings settings) =>
        Hash(new { Kind = "mail", Domain = Domain(domain), Expectations = expectations, Settings = Settings(settings) });

    public static string GroupAssignment(Group group, IEnumerable<Domain> domains, DomainBaseline? selected, DnsRecordSettings settings) =>
        Hash(new { Kind = "group", Group = Group(group), Selected = Baseline(selected),
            Domains = domains.OrderBy(d => d.Id).Select(Domain).ToArray(), Settings = Settings(settings) });

    public static async Task<IDbContextTransaction> LockAsync(DotMarcDbContext db, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is not null || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Baseline reviews require a clean context without an existing transaction.");
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await db.Database.ExecuteSqlRawAsync("""
                LOCK TABLE "DomainBaselines", "Domains", "Groups", "DomainGroup", "DnsRecordSettings"
                IN SHARE ROW EXCLUSIVE MODE
                """, cancellationToken).ConfigureAwait(false);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static void Check(string? expected, string actual)
    {
        if (string.IsNullOrEmpty(expected) || !string.Equals(expected, actual, StringComparison.Ordinal))
            throw new StaleBaselinePreviewException();
    }
}
