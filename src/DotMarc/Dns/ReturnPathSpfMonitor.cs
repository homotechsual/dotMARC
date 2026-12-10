using System.Text.Json;
using DotMarc.Data;
using DotMarc.Reporting;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Dns;

public static class ReturnPathSpfMonitor
{
    public static async Task RefreshAsync(DotMarcDbContext db, Domain domain, ISpfDnsChecker checker,
        ILogger logger, CancellationToken cancellationToken, bool force = false)
    {
        var cutoff = DomainStatistics.GetWindowCutoffUtc();
        var observations = await db.ReportRecordAuthDetails.AsNoTracking()
            .Where(detail => detail.ReportRecord.Report.DomainId == domain.Id && detail.ReportRecord.Report.ReceivedUtc >= cutoff
                && detail.Mechanism == DmarcAuthMechanism.Spf && detail.Scope != null && detail.Scope.ToLower() == "mfrom")
            .Select(detail => new ReturnPathObservation(detail.ReportRecordId, detail.Domain, detail.Result,
                detail.ReportRecord.SpfResult, detail.ReportRecord.DkimResult, detail.ReportRecord.MessageCount,
                detail.ReportRecord.Report.DateRangeEndUtc))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var routes = ReturnPathEvidence.Build(domain.Name, observations).Where(route => route.IsSubdomain)
            .Take(ReturnPathEvidence.MaxCheckedSubdomains).ToList();
        var saved = await db.ReturnPathSpfChecks.Where(check => check.DomainId == domain.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        var names = routes.Select(route => route.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        db.ReturnPathSpfChecks.RemoveRange(saved.Where(check => !names.Contains(check.Name)));
        foreach (var route in routes)
        {
            var check = saved.SingleOrDefault(candidate => candidate.Name == route.Name);
            if (check is null)
            {
                check = new ReturnPathSpfCheck { DomainId = domain.Id, Name = route.Name };
                db.ReturnPathSpfChecks.Add(check);
            }
            if (!force && check.Error is null && check.CheckedUtc >= DateTimeOffset.UtcNow.AddHours(-24)) continue;
            try
            {
                var result = await checker.CheckAsync(route.Name, cancellationToken).ConfigureAwait(false);
                check.Status = result.Status;
                check.Detail = result.Detail;
                check.CheckedUtc = DateTimeOffset.UtcNow;
                check.Error = null;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                && exception is HttpRequestException or OperationCanceledException or JsonException)
            {
                logger.LogWarning(exception, "Return-Path SPF check failed for {ReturnPath} on {Domain}", route.Name, domain.Name);
                check.Error = "The live SPF lookup failed. Any previous result below is historical; retry the check.";
            }
        }
    }
}
