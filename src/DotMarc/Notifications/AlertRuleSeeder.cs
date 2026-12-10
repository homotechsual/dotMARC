using System.Text.Json;
using DotMarc.Data;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Notifications;

/// <summary>Creates missing default rules without changing existing rules.</summary>
public static class AlertRuleSeeder
{
    /// <summary>The pack, with every parameter written out.</summary>
    public static List<AlertRule> DefaultPack()
    {
        return AlertRuleKinds.All
            .Select((kind, index) => new AlertRule
            {
                Kind = kind.Key,
                Name = kind.DisplayName,
                Severity = kind.DefaultSeverity,
                Enabled = kind.EnabledByDefault,
                Position = index * 10,
                StopProcessing = true,
                DefaultKey = kind.Key,
                ShowOnDashboard = kind.Key == AlertTypes.PsaConnectionLost,
                ParametersJson = JsonSerializer.Serialize(kind.Parameters.ToDictionary(parameter => parameter.Key, parameter => parameter.Default))
            })
            .ToList();
    }

    /// <summary>Adds any default rule that is missing (never touching one that exists, so an administrator's changes stay), hands
    /// alerts that have no rule to their type's default rule when it added any.</summary>
    public static async Task EnsureDefaultPackAsync(DotMarcDbContext context, CancellationToken cancellationToken)
    {
        if (await CreateMissingAsync(context, cancellationToken).ConfigureAwait(false))
        {
            await AdoptAlertsAsync(context, cancellationToken).ConfigureAwait(false);
        }

        await context.Database.ExecuteSqlRawAsync(
            """
            UPDATE "AlertTicketRules" AS ticket
            SET "AlertRuleId" = rule."Id"
            FROM "AlertRules" AS rule
            WHERE ticket."AlertRuleId" IS NULL AND ticket."AlertType" = rule."DefaultKey"
            """, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Two instances starting together both try the insert: the unique <see cref="AlertRule.DefaultKey"/> index makes one
    /// lose, and the loser carries on with the winner's rows. True when there was anything to add.</summary>
    private static async Task<bool> CreateMissingAsync(DotMarcDbContext context, CancellationToken cancellationToken)
    {
        var existingKeys = (await context.AlertRules.AsNoTracking()
                .Where(rule => rule.DefaultKey != null)
                .Select(rule => rule.DefaultKey!)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet(StringComparer.Ordinal);
        var missing = DefaultPack().Where(rule => !existingKeys.Contains(rule.DefaultKey!)).ToList();
        if (missing.Count == 0)
        {
            return false;
        }

        context.AlertRules.AddRange(missing);
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException)
        {
            // Another instance seeded first. Forget our copies; the winner's rows are what is stored.
            foreach (var rule in missing)
            {
                context.Entry(rule).State = EntityState.Detached;
            }
        }

        return true;
    }

    private static async Task AdoptAlertsAsync(DotMarcDbContext context, CancellationToken cancellationToken)
    {
        var defaultRules = await context.AlertRules.AsNoTracking()
            .Where(rule => rule.DefaultKey != null)
            .Select(rule => new { rule.Id, rule.Kind })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var defaultRule in defaultRules)
        {
            var kind = defaultRule.Kind;
            var ruleId = defaultRule.Id;
            await context.AlertEvents
                .Where(alert => alert.AlertRuleId == null && alert.AlertType == kind)
                .ExecuteUpdateAsync(setters => setters.SetProperty(alert => alert.AlertRuleId, ruleId), cancellationToken)
                .ConfigureAwait(false);
        }
    }

}
