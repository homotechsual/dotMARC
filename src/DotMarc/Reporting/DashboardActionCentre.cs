using DotMarc.Baselines;
using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.Notifications;

namespace DotMarc.Reporting;

public sealed record DashboardProblem(string Description, string Action, string Tab, bool NeedsChecking = false);
public sealed record DashboardAttention(Domain Domain, IReadOnlyList<DashboardProblem> Problems, int SenderReviews, double? PassRate, bool MissingReport)
{
    public bool MatchesCategory(string category) => category switch
    {
        "dns" => Problems.Any(problem => !problem.NeedsChecking && problem.Action != "Investigate reports"),
        "missing" => MissingReport,
        "senders" => SenderReviews > 0,
        "checking" => Problems.Any(problem => problem.NeedsChecking),
        "action" => HasConfirmedProblem || SenderReviews > 0,
        _ => throw new ArgumentException("Unknown attention category.", nameof(category))
    };
    public bool MatchesCategories(string? categories) => categories is null || categories.Split(',').Any(MatchesCategory);
    public bool HasConfirmedProblem => Problems.Any(problem => !problem.NeedsChecking);
    public int Priority => HasConfirmedProblem ? 0 : SenderReviews > 0 ? 1 : 2;
}

public sealed record DashboardInvestigation(Domain Domain, IReadOnlyList<Report> Reports, long Quarantined, long Rejected, double? PassRate)
{
    public long Total => Quarantined + Rejected;
}

public sealed record DashboardDay(DateOnly Date, long Quarantined, long Rejected);

/// <summary>Scoped, filtered facts, not a baseline health score. Seven UTC calendar days include today,
/// bucketed by report receipt, because individual messages have no timestamp.</summary>
public sealed record DashboardActionCentre(
    int DomainCount, int MonitoredCount, long Messages, int Reports, int ReportingSources, double? PassRate,
    int MissingReports, int SenderReviews, long SevenDayMessages, DateTimeOffset SnapshotUtc,
    IReadOnlyList<DashboardAttention> Attention, IReadOnlyList<DashboardInvestigation> Investigations,
    IReadOnlyList<DashboardDay> Days)
{
    public long Quarantined => Days.Sum(day => day.Quarantined);
    public long Rejected => Days.Sum(day => day.Rejected);
    public int ProblemDomains => Attention.Count(row => row.HasConfirmedProblem || row.SenderReviews > 0);
    public int UncheckedDomains => Attention.Count(row => row.Problems.Any(problem => problem.NeedsChecking));

    public static DashboardActionCentre Build(
        IReadOnlyList<Domain> domains, IReadOnlyDictionary<int, int> senderReviews, DnsRecordSettings settings, DateTimeOffset now, AlertRuleSet? rules = null)
    {
        now = now.ToUniversalTime();
        rules ??= AlertRuleSet.Defaults();
        var cutoff = DomainStatistics.GetWindowCutoffUtc(now);
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var firstDay = today.AddDays(-6);
        var sevenDayCutoff = new DateTimeOffset(firstDay.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var attention = new List<DashboardAttention>();
        var investigations = new List<DashboardInvestigation>();
        var reports = domains.SelectMany(domain => domain.Reports).Where(report => report.ReceivedUtc >= cutoff && report.ReceivedUtc <= now).ToList();
        var total = reports.SelectMany(report => report.Records).Sum(record => (long)record.MessageCount);
        var passing = reports.SelectMany(report => report.Records).Where(DomainStatistics.IsPassing).Sum(record => (long)record.MessageCount);
        var missing = 0;
        foreach (var domain in domains)
        {
            var problems = Problems(domain, settings);
            var reportMissing = MissingReportCheck.IsOverdue(domain, rules, now);
            if (reportMissing)
            {
                missing++;
                var since = domain.LastReportReceivedUtc ?? domain.FirstSeenUtc;
                var elapsedDays = (int)(now - since).TotalDays;
                problems.Add(new($"No DMARC aggregate reports received for {elapsedDays} days", "Investigate reports", "overview"));
            }
            var reviews = senderReviews.GetValueOrDefault(domain.Id);
            if (problems.Count > 0 || reviews > 0)
                attention.Add(new(domain, problems, reviews, CalculatePassRate(domain.Reports.Where(report => report.ReceivedUtc >= cutoff && report.ReceivedUtc <= now)), reportMissing));

            var recent = domain.Reports.Where(report => report.ReceivedUtc >= sevenDayCutoff && report.ReceivedUtc <= now).ToList();
            var quarantined = Volume(recent, DispositionResult.Quarantine);
            var rejected = Volume(recent, DispositionResult.Reject);
            if (quarantined + rejected > 0)
                investigations.Add(new(domain, recent, quarantined, rejected, CalculatePassRate(recent)));
        }
        var daily = investigations.SelectMany(row => row.Reports).SelectMany(report => report.Records.Select(record =>
            (Day: DateOnly.FromDateTime(report.ReceivedUtc.UtcDateTime), record.Disposition, record.MessageCount))).ToList();
        var days = Enumerable.Range(0, 7).Select(offset =>
        {
            var day = firstDay.AddDays(offset);
            return new DashboardDay(day,
                daily.Where(entry => entry.Day == day && entry.Disposition == DispositionResult.Quarantine).Sum(entry => (long)entry.MessageCount),
                daily.Where(entry => entry.Day == day && entry.Disposition == DispositionResult.Reject).Sum(entry => (long)entry.MessageCount));
        }).ToList();
        return new(domains.Count, domains.Count(domain => domain.IsMonitored), total, reports.Count,
            reports.Select(report => report.ReportingOrg).Distinct().Count(), total == 0 ? null : (double)passing / total,
            missing, domains.Sum(domain => senderReviews.GetValueOrDefault(domain.Id)),
            reports.Where(report => report.ReceivedUtc >= sevenDayCutoff).SelectMany(report => report.Records).Sum(record => (long)record.MessageCount), now,
            attention.OrderBy(row => row.Priority).ThenByDescending(row => row.Problems.Count(problem => !problem.NeedsChecking))
                .ThenByDescending(row => row.SenderReviews).ThenBy(row => row.Domain.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            investigations.OrderByDescending(row => row.Total).ThenBy(row => row.Domain.Name, StringComparer.OrdinalIgnoreCase).ToList(), days);
    }

    public static string DomainUrl(Domain domain, string tab = "overview") => $"/domains/{Uri.EscapeDataString(domain.Name)}/{tab}";
    private static bool RequiresReportingDestination(Domain domain) => DomainBaselineResolver.OperationalReportingDestination(domain);
    private static long Volume(IEnumerable<Report> reports, DispositionResult disposition) =>
        reports.SelectMany(report => report.Records).Where(record => record.Disposition == disposition).Sum(record => (long)record.MessageCount);
    private static double? CalculatePassRate(IEnumerable<Report> reports)
    {
        var records = reports.SelectMany(report => report.Records).ToList();
        var total = records.Sum(record => (long)record.MessageCount);
        return total == 0 ? null : (double)records.Where(DomainStatistics.IsPassing).Sum(record => (long)record.MessageCount) / total;
    }

    private static List<DashboardProblem> Problems(Domain domain, DnsRecordSettings settings)
    {
        var problems = new List<DashboardProblem>();
        void Add(string description, bool checking = false, string tab = "overview") =>
            problems.Add(new(description, checking ? "Check configuration" : "Review configuration", tab, checking));
        var expectations = DomainBaselineResolver.Resolve(domain);
        if (expectations.SendingProhibited.Conflict || expectations.ReceivingProhibited.Conflict
            || expectations.RequireDmarcReporting.Conflict || expectations.ExpectRegularReports.Conflict)
            Add("Domain baseline expectations conflict; existing settings remain in use until resolved");
        if (domain.DmarcCheckStatus == DmarcCheckStatus.NotChecked)
            Add("DMARC has not been checked", true);
        else if (domain.DmarcCheckStatus == DmarcCheckStatus.MissingOwnRecord)
            Add("No DMARC record");
        else if (domain.DmarcCheckStatus == DmarcCheckStatus.Misconfigured)
        {
            // The stored status also flags an intentionally different/missing rua. Without a reporting
            // requirement, use the actual record syntax instead of treating dotMARC's absence as a fault.
            if (RequiresReportingDestination(domain))
                Add("DMARC record or reporting destination is misconfigured");
            else if (domain.DmarcRecords.Count == 0)
                Add("DMARC record needs verification", true);
            else
            {
                var analysis = DmarcRecordAnalysis.Analyse(domain.DmarcRecords);
                if (analysis.Records.Count == 0 || analysis.Problems.Any(problem => problem.Kind.IsBreaking()))
                    Add("DMARC record is malformed");
            }
        }
        else if (domain.DmarcCheckStatus == DmarcCheckStatus.TooManyReportAddresses)
            Add("Too many DMARC reporting addresses");
        if (domain.DmarcAuthorizationCheckStatus == DmarcAuthorizationCheckStatus.Missing || domain.DmarcCheckStatus == DmarcCheckStatus.MissingAuthorizationRecord)
            Add("DMARC reporting authorization is missing");
        else if (RequiresReportingDestination(domain) && domain.DmarcAuthorizationCheckStatus == DmarcAuthorizationCheckStatus.NotChecked)
        {
            Add("DMARC reporting authorization has not been checked", true);
        }
        if (domain.SpfCheckStatus == SpfCheckStatus.NotChecked)
            Add("SPF has not been checked", true);
        else if (domain.SpfCheckStatus is not (SpfCheckStatus.Ok or SpfCheckStatus.NullSpf))
            Add($"SPF: {SpfStatusPresentation.GetLabel(domain.SpfCheckStatus)}");
        else if (DomainBaselineResolver.OperationalSending(domain) && domain.SpfCheckStatus == SpfCheckStatus.Ok)
            Add("No-sending intent conflicts with SPF authorizations");
        if (DomainBaselineResolver.OperationalReceiving(domain) && domain.MxCheckStatus != MxCheckStatus.NullMx)
            Add(domain.MxCheckStatus == MxCheckStatus.NotChecked ? "No-receiving MX needs verification" : "No-receiving intent requires sole null MX", domain.MxCheckStatus == MxCheckStatus.NotChecked);
        else if (domain.MxCheckStatus == MxCheckStatus.Misconfigured)
            Add("MX record is misconfigured");
        if (DkimSelectorResolver.Resolve(domain).Count > 0)
        {
            if (DomainBaselineResolver.OperationalSending(domain))
            {
                if (domain.DkimCheckStatus is DkimCheckStatus.NotConfigured or DkimCheckStatus.Missing or DkimCheckStatus.Ok)
                    Add("DKIM no-sender state needs verification", true);
                else if (domain.DkimCheckStatus != DkimCheckStatus.NoSendingKeys)
                    Add($"DKIM: {DkimStatusPresentation.GetLabel(domain.DkimCheckStatus)}");
            }
            else if (domain.DkimCheckStatus == DkimCheckStatus.NotConfigured)
                Add("Configured DKIM selectors have not been checked", true);
            else if (domain.DkimCheckStatus != DkimCheckStatus.Ok)
                Add($"DKIM: {DkimStatusPresentation.GetLabel(domain.DkimCheckStatus)}");
        }
        if (!DomainBaselineResolver.OperationalReceiving(domain))
        {
            if (domain.MtaStsEnabled)
            {
                if (domain.MtaStsStatus == MtaStsStatus.Failed)
                    Add("MTA-STS hosting failed", tab: "mta-sts");
                else if (domain.MtaStsStatus != MtaStsStatus.Active)
                    Add($"MTA-STS: {MtaStsStatusPresentation.GetLabel(domain.MtaStsStatus)}", true, "mta-sts");
                if (domain.TlsrptCheckStatus == TlsrptCheckStatus.NotChecked)
                    Add("TLS reporting has not been checked", true, "mta-sts");
                else if (domain.TlsrptCheckStatus != TlsrptCheckStatus.Ok)
                    Add("TLS reporting record is missing or misconfigured", tab: "mta-sts");
            }
        }
        if (domain.IsMonitored)
        {
            var target = DmarcTargetResolver.Resolve(domain, settings);
            var outcome = DmarcTargetCheck.Outcome(domain, target);
            if (outcome == DmarcTargetOutcome.Below)
                Add($"Below DMARC target: {string.Join("; ", DmarcTargetCheck.Reasons(domain, target))}");
            else if (outcome == DmarcTargetOutcome.NeedsChecking && domain.DmarcCheckStatus != DmarcCheckStatus.NotChecked)
                Add("DMARC target needs a recorded DNS check", true);
        }
        return problems;
    }
}
