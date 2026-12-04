using DotMarc.Data;
using DotMarc.Psa;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Notifications;

internal static class ScheduledTicketDelivery
{
    public static async Task DeliverAsync(IDbContextFactory<DotMarcDbContext> factory, IPsaTicketService tickets, ILogger logger, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var queue = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await queue.AlertTicketDeliveries
            .Where(delivery => delivery.State == AlertTicketDeliveryState.Pending && delivery.Trigger == AlertTicketTrigger.Escalation
                && queue.AlertEvents.Any(alert => alert.Id == delivery.AlertEventId && !alert.IsResolved && alert.EscalatedUtc == null
                    && !queue.AlertRules.Any(rule => rule.Id == alert.AlertRuleId && rule.EscalateAfterMinutes != null)))
            .ExecuteUpdateAsync(update => update
                .SetProperty(delivery => delivery.State, AlertTicketDeliveryState.Failed)
                .SetProperty(delivery => delivery.Failure, "The alert's rule no longer has escalation configured."),
                cancellationToken).ConfigureAwait(false);
        var ids = await queue.AlertEvents.AsNoTracking()
            .Where(alert => !alert.IsResolved && alert.TicketDelivery != null
                && alert.TicketDelivery.State == AlertTicketDeliveryState.Pending
                && (alert.TicketDelivery.Trigger == AlertTicketTrigger.Immediate
                    || (alert.TicketDelivery.Trigger == AlertTicketTrigger.Delay && alert.TicketDelivery.DueUtc <= now)
                    || (alert.TicketDelivery.Trigger == AlertTicketTrigger.Escalation && alert.EscalatedUtc != null)))
            .OrderBy(alert => alert.CreatedUtc).ThenBy(alert => alert.Id)
            .Select(alert => alert.Id).ToListAsync(cancellationToken).ConfigureAwait(false);

        foreach (var id in ids)
        {
            await DeliverOneAsync(factory, tickets, logger, id, cancellationToken).ConfigureAwait(false);
        }
    }

    public static async Task DeliverOneAsync(IDbContextFactory<DotMarcDbContext> factory, IPsaTicketService tickets, ILogger logger, int id, CancellationToken cancellationToken)
    {
        await using var locked = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await locked.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var subject = await locked.AlertEvents.AsNoTracking().Where(candidate => candidate.Id == id)
            .Select(candidate => new { candidate.DomainName, candidate.AlertType }).SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (subject is null)
        {
            return;
        }
        var lockKey = System.Text.Json.JsonSerializer.Serialize(new[] { subject.DomainName, subject.AlertType });
        await locked.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken).ConfigureAwait(false);
        var alert = await locked.AlertEvents
            .FromSqlInterpolated($"SELECT * FROM \"AlertEvents\" WHERE \"Id\" = {id} FOR NO KEY UPDATE")
            .SingleOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (alert is null || alert.IsResolved)
        {
            return;
        }

        await using var queue = await factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var delivery = await queue.AlertTicketDeliveries.SingleAsync(item => item.AlertEventId == id, cancellationToken).ConfigureAwait(false);
        if (delivery.State != AlertTicketDeliveryState.Pending)
        {
            return;
        }

        var blocked = await queue.AlertEvents.AsNoTracking().AnyAsync(other =>
            other.Id != id && !other.IsResolved && other.DomainName == alert.DomainName && other.AlertType == alert.AlertType
            && other.TicketDelivery != null
            && (other.TicketDelivery.State == AlertTicketDeliveryState.Attempting || other.TicketDelivery.State == AlertTicketDeliveryState.Failed),
            cancellationToken).ConfigureAwait(false);
        if (blocked)
        {
            delivery.State = AlertTicketDeliveryState.Failed;
            delivery.Failure = "Another open alert has a failed or uncertain ticket delivery. Check the PSA before creating another ticket.";
            await queue.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // Persist before making any external request. If the process stops, Attempting is an unknown outcome, not a safe retry.
        delivery.State = AlertTicketDeliveryState.Attempting;
        await queue.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var failed = await tickets.CreateTicketsAsync(locked, alert, cancellationToken).ConfigureAwait(false);
            await locked.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            delivery.State = failed.Count == 0 ? AlertTicketDeliveryState.Completed : AlertTicketDeliveryState.Failed;
            delivery.Failure = failed.Count == 0 ? null
                : $"Ticket creation failed or its outcome is unknown for: {string.Join(", ", failed.Select(psa => psa.DisplayName()))}. Check the PSA before creating another ticket.";
            await queue.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Scheduled ticket delivery failed for alert {AlertId}; its outcome may be unknown.", id);
            delivery.State = AlertTicketDeliveryState.Failed;
            delivery.Failure = "Ticket delivery failed or its outcome is unknown. Check the PSA before creating another ticket.";
            await queue.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
