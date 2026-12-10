using System.Globalization;

namespace DotMarc.Notifications;

/// <summary>One scope entry as the editor or a caller supplies it.</summary>
public sealed record AlertRuleScopeInput(AlertRuleScopeTarget Target, int TargetId, bool Exclude);

/// <summary>Everything about a rule that an administrator can set. <see cref="Parameters"/> holds the values for the kind's
/// parameters, as text; one the caller leaves out means the default.</summary>
public sealed record AlertRuleInput(
    string Name,
    bool Enabled,
    string Severity,
    bool StopProcessing,
    int? CooldownMinutes,
    int? AutoCloseDays,
    IReadOnlyDictionary<string, string> Parameters,
    IReadOnlyList<AlertRuleScopeInput> Scope,
    AlertDestinationMode DestinationMode = AlertDestinationMode.All,
    IReadOnlyList<int>? DestinationIds = null,
    AlertTicketMode TicketMode = AlertTicketMode.FollowRules,
    AlertQuietMode QuietMode = AlertQuietMode.Off,
    int? QuietStartMinutes = null,
    int? QuietEndMinutes = null,
    bool QuietIgnoredForCritical = true,
    int? EscalateAfterMinutes = null,
    IReadOnlyList<int>? EscalationDestinationIds = null,
    AlertTicketPsaMode TicketPsaMode = AlertTicketPsaMode.All,
    IReadOnlyList<DotMarc.Psa.PsaKind>? TicketPsaIds = null,
    DotMarc.Psa.PsaTicketOverrides? TicketOverrides = null,
    AlertTicketPolicyOverrides? TicketPolicy = null,
    AlertTicketTrigger TicketTrigger = AlertTicketTrigger.Immediate,
    int? TicketDelayMinutes = null,
    int? MinimumDomainAgeDays = null,
    bool ShowOnDashboard = false);

/// <summary>Checks a rule against its kind's description. Every problem is a sentence that names the field, so a person can fix it
/// without guessing; all problems are returned, not just the first.</summary>
public static class AlertRuleValidator
{
    public const int MaxNameLength = 200;
    public const int MaxCooldownMinutes = 10080;
    public const int MaxAutoCloseDays = 365;
    public const int MaxMinimumDomainAgeDays = 3650;
    public const int MinEscalateAfterMinutes = 5;
    public const int MaxEscalateAfterMinutes = 10080;

    public static IReadOnlyList<string> Problems(string kind, AlertRuleInput input)
    {
        var problems = new List<string>();
        if (AlertRuleKinds.Find(kind) is not { } definition)
        {
            problems.Add($"'{kind}' is not a kind of alert dotMARC raises.");
            return problems;
        }

        if (string.IsNullOrWhiteSpace(input.Name))
        {
            problems.Add("Name is required.");
        }
        else if (input.Name.Length > MaxNameLength)
        {
            problems.Add($"Name must be {MaxNameLength} characters or fewer.");
        }

        if (!AlertSeverities.All.Contains(input.Severity))
        {
            problems.Add($"Severity must be {string.Join(", ", AlertSeverities.All.Take(AlertSeverities.All.Count - 1))} or {AlertSeverities.All[^1]}.");
        }

        if (input.CooldownMinutes is < 0 or > MaxCooldownMinutes)
        {
            problems.Add($"Cooldown must be from 0 to {MaxCooldownMinutes} minutes.");
        }

        if (input.AutoCloseDays is { } autoCloseDays)
        {
            if (!definition.HasAutoClose)
            {
                problems.Add("Close after (days) doesn't apply to this kind of alert.");
            }
            else if (autoCloseDays is < 0 or > MaxAutoCloseDays)
            {
                problems.Add($"Close after (days) must be from 0 to {MaxAutoCloseDays}.");
            }
        }

        if (input.MinimumDomainAgeDays is { } minimumAge)
        {
            if (!definition.HasDomainScope)
                problems.Add("Minimum domain age only applies to domain alerts.");
            else if (minimumAge is < 1 or > MaxMinimumDomainAgeDays)
                problems.Add($"Minimum domain age must be from 1 to {MaxMinimumDomainAgeDays} days.");
        }

        problems.AddRange(QuietHoursProblems(input));
        if (input.EscalateAfterMinutes is { } escalateAfter && (escalateAfter < MinEscalateAfterMinutes || escalateAfter > MaxEscalateAfterMinutes))
        {
            problems.Add($"Escalate after must be from {MinEscalateAfterMinutes} to {MaxEscalateAfterMinutes} minutes.");
        }

        if (!Enum.IsDefined(input.TicketPsaMode))
        {
            problems.Add("Ticket PSA mode must be All or Selected.");
        }
        if (!Enum.IsDefined(input.TicketTrigger))
        {
            problems.Add("Ticket timing must be immediate, delayed or on escalation.");
        }
        if (input.TicketTrigger == AlertTicketTrigger.Delay && input.TicketDelayMinutes is not (>= 1 and <= MaxCooldownMinutes))
        {
            problems.Add($"Ticket delay must be from 1 to {MaxCooldownMinutes} minutes.");
        }
        if (input.TicketTrigger == AlertTicketTrigger.Escalation && input.EscalateAfterMinutes is null)
        {
            problems.Add("Ticket creation on escalation requires an escalation time.");
        }
        if (!definition.HasDomainScope && input.TicketTrigger != AlertTicketTrigger.Immediate)
        {
            problems.Add("Ticket timing only applies to domain alerts.");
        }
        if (input.TicketPsaIds is { } psaIds && psaIds.Any(psa => !Enum.IsDefined(psa)))
        {
            problems.Add("A selected ticket PSA is not a known PSA.");
        }
        if (input.TicketOverrides is { } ticketOverrides)
        {
            problems.AddRange(ticketOverrides.Problems());
            if (!definition.HasDomainScope)
            {
                problems.Add("Ticket overrides only apply to domain alerts.");
            }
        }
        if (input.TicketPolicy is { } ticketPolicy)
        {
            if (!definition.HasDomainScope) problems.Add("Ticket policy overrides only apply to domain alerts.");
            if (ticketPolicy.Groups is null) problems.Add("Ticket policy groups must be provided.");
            else if (ticketPolicy.Groups.Keys.Any(id => id <= 0)) problems.Add("Ticket policy group IDs must be positive.");
        }

        foreach (var (key, value) in input.Parameters)
        {
            var parameter = definition.Parameters.FirstOrDefault(candidate => candidate.Key == key);
            if (parameter is null)
            {
                problems.Add($"'{key}' is not a setting of this kind of alert.");
            }
            else if (ParameterProblem(parameter, value) is { } problem)
            {
                problems.Add(problem);
            }
        }

        problems.AddRange(ScopeProblems(definition, input.Scope));
        return problems;
    }

    private static IEnumerable<string> QuietHoursProblems(AlertRuleInput input)
    {
        foreach (var minutes in new[] { input.QuietStartMinutes, input.QuietEndMinutes })
        {
            if (minutes is < 0 or >= QuietHours.MinutesInDay)
            {
                yield return "Quiet hours start and end must be times of day from 0:00 to 23:59.";
                yield break;
            }
        }

        if (input.QuietMode == AlertQuietMode.Off)
        {
            yield break;
        }

        if (input.QuietStartMinutes is null || input.QuietEndMinutes is null)
        {
            yield return "Quiet hours need a start and an end time.";
        }
        else if (input.QuietStartMinutes == input.QuietEndMinutes)
        {
            yield return "Quiet hours need a start and an end time that are different.";
        }
    }

    private static string? ParameterProblem(AlertRuleParameterDefinition parameter, string value)
    {
        if (parameter.Type == AlertRuleParameterType.Integer)
        {
            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number >= parameter.Min && number <= parameter.Max
                ? null
                : $"{parameter.Label} must be a whole number from {parameter.Min} to {parameter.Max}.";
        }

        return parameter.Choices!.Any(choice => choice.Value == value)
            ? null
            : $"{parameter.Label} must be one of: {string.Join(", ", parameter.Choices!.Select(choice => choice.Label))}.";
    }

    private static IEnumerable<string> ScopeProblems(AlertRuleKind definition, IReadOnlyList<AlertRuleScopeInput> scope)
    {
        if (scope.Count == 0)
        {
            yield break;
        }

        if (!definition.HasDomainScope)
        {
            yield return "This kind of alert is not about a domain, so it has no scope.";
            yield break;
        }

        if (scope.Any(entry => entry.TargetId <= 0))
        {
            yield return "A scope entry has no group, tag or domain selected.";
        }

        if (scope.GroupBy(entry => (entry.Target, entry.TargetId, entry.Exclude)).Any(group => group.Count() > 1))
        {
            yield return "The same scope entry is listed twice.";
        }
    }
}
