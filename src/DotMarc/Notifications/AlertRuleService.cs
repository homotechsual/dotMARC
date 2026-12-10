using System.Globalization;
using System.Text.Json;
using DotMarc.Audit;
using DotMarc.Data;
using DotMarc.Psa;
using Microsoft.EntityFrameworkCore;

namespace DotMarc.Notifications;

/// <summary>A rule change was refused. <see cref="Problems"/> are sentences a person can act on, each naming the field.</summary>
public sealed class AlertRuleValidationException(IReadOnlyList<string> problems) : Exception(string.Join(" ", problems))
{
    public IReadOnlyList<string> Problems { get; } = problems;
}

/// <summary>The one way to create, change, order and delete alert rules: validated against the kind's description and recorded in
/// the audit log. Who may do it is decided by the caller (the Manage alert rules permission); this does not check.</summary>
public static class AlertRuleService
{
    private const int PositionStep = 10;

    public static async Task<AlertRule> CreateAsync(DotMarcDbContext context, AuditActor actor, string kind, AlertRuleInput input, CancellationToken cancellationToken = default)
    {
        var problems = AlertRuleValidator.Problems(kind, input).ToList();
        await AddDuplicateNameProblemAsync(context, kind, input.Name, exceptRuleId: null, problems, cancellationToken).ConfigureAwait(false);
        await AddUnknownDestinationProblemAsync(context, input, problems, cancellationToken).ConfigureAwait(false);
        await AddUnknownEscalationProblemAsync(context, input, problems, cancellationToken).ConfigureAwait(false);
        await AddUnknownTicketGroupsProblemAsync(context, input, null, problems, cancellationToken).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            throw new AlertRuleValidationException(problems);
        }

        // New rules go first, so a rule made for one client applies before the default does.
        var lowestPosition = await context.AlertRules.Where(rule => rule.Kind == kind).MinAsync(rule => (int?)rule.Position, cancellationToken).ConfigureAwait(false);
        var created = new AlertRule
        {
            Kind = kind,
            Name = input.Name.Trim(),
            Enabled = input.Enabled,
            Severity = input.Severity,
            Position = (lowestPosition ?? PositionStep) - PositionStep,
            StopProcessing = input.StopProcessing,
            CooldownMinutes = input.CooldownMinutes,
            AutoCloseDays = input.AutoCloseDays,
            MinimumDomainAgeDays = input.MinimumDomainAgeDays,
            ShowOnDashboard = input.ShowOnDashboard,
            ParametersJson = JsonSerializer.Serialize(FullParameters(kind, input.Parameters)),
            Scope = [.. input.Scope.Select(entry => new AlertRuleScopeEntry { Target = entry.Target, TargetId = entry.TargetId, Exclude = entry.Exclude })],
            DestinationMode = input.DestinationMode,
            TicketMode = input.TicketMode,
            Destinations = [.. WantedDestinationIds(input).Select(id => new AlertRuleDestination { AlertDestinationId = id })],
            TicketPsaMode = input.TicketPsaMode,
            TicketTrigger = input.TicketTrigger,
            TicketDelayMinutes = input.TicketTrigger == AlertTicketTrigger.Delay ? input.TicketDelayMinutes : null,
            TicketPsas = [.. WantedTicketPsas(input).Select(psa => new AlertRulePsa { Psa = psa })],
            TicketOverridesJson = input.TicketOverrides is null ? null : JsonSerializer.Serialize(input.TicketOverrides),
            TicketPolicyJson = input.TicketPolicy is null ? null : JsonSerializer.Serialize(input.TicketPolicy),
            QuietMode = input.QuietMode,
            QuietStartMinutes = input.QuietStartMinutes,
            QuietEndMinutes = input.QuietEndMinutes,
            QuietIgnoredForCritical = input.QuietIgnoredForCritical,
            EscalateAfterMinutes = input.EscalateAfterMinutes,
            EscalationDestinations = [.. WantedEscalationIds(input).Select(id => new AlertRuleEscalationDestination { AlertDestinationId = id })]
        };
        context.AlertRules.Add(created);
        await AuditLog.SaveAndRecordAsync(
            context,
            () => AuditLog.Record(context, actor, AuditActions.AlertRuleCreated, AuditTarget.For(created), $"Created the alert rule '{created.Name}'"),
            cancellationToken).ConfigureAwait(false);
        return created;
    }

    public static async Task UpdateAsync(DotMarcDbContext context, AuditActor actor, int ruleId, AlertRuleInput input, CancellationToken cancellationToken = default)
    {
        var rule = await LoadAsync(context, ruleId, cancellationToken).ConfigureAwait(false);
        var problems = AlertRuleValidator.Problems(rule.Kind, input).ToList();
        await AddDuplicateNameProblemAsync(context, rule.Kind, input.Name, rule.Id, problems, cancellationToken).ConfigureAwait(false);
        await AddUnknownDestinationProblemAsync(context, input, problems, cancellationToken).ConfigureAwait(false);
        await AddUnknownEscalationProblemAsync(context, input, problems, cancellationToken).ConfigureAwait(false);
        await AddUnknownTicketGroupsProblemAsync(context, input, rule.TicketPolicyJson, problems, cancellationToken).ConfigureAwait(false);
        if (problems.Count > 0)
        {
            throw new AlertRuleValidationException(problems);
        }

        var oldParameters = ParseParameters(rule.ParametersJson);
        var newParameters = FullParameters(rule.Kind, input.Parameters);
        var names = await ScopeNamesAsync(context, rule.Scope.Select(entry => (entry.Target, entry.TargetId)).Concat(input.Scope.Select(entry => (entry.Target, entry.TargetId))), cancellationToken).ConfigureAwait(false);
        var changes = new AuditChanges()
            .Field("Name", rule.Name, input.Name.Trim())
            .Field("Enabled", rule.Enabled, input.Enabled)
            .Field("Severity", rule.Severity, input.Severity)
            .Field("Stop processing", rule.StopProcessing, input.StopProcessing)
            .Field("Cooldown (minutes)", rule.CooldownMinutes, input.CooldownMinutes)
            .Field("Close after (days)", rule.AutoCloseDays, input.AutoCloseDays)
            .Field("Minimum domain age (days)", rule.MinimumDomainAgeDays, input.MinimumDomainAgeDays)
            .Field("Show on dashboard", rule.ShowOnDashboard, input.ShowOnDashboard)
            .Field("Ticket mode", rule.TicketMode.ToString(), input.TicketMode.ToString())
            .Field("Ticket PSA mode", rule.TicketPsaMode.ToString(), input.TicketPsaMode.ToString())
            .Field("Ticket timing", rule.TicketTrigger.ToString(), input.TicketTrigger.ToString())
            .Field("Ticket delay (minutes)", rule.TicketDelayMinutes, input.TicketTrigger == AlertTicketTrigger.Delay ? input.TicketDelayMinutes : null)
            .Field("Ticket provider overrides", rule.TicketOverridesJson, input.TicketOverrides is null ? null : JsonSerializer.Serialize(input.TicketOverrides))
            .Field("Ticket policy overrides", rule.TicketPolicyJson, input.TicketPolicy is null ? null : JsonSerializer.Serialize(input.TicketPolicy))
            .Field("Quiet mode", rule.QuietMode.ToString(), input.QuietMode.ToString())
            .Field("Quiet hours", QuietWindowText(rule.QuietMode, rule.QuietStartMinutes, rule.QuietEndMinutes), QuietWindowText(input.QuietMode, input.QuietStartMinutes, input.QuietEndMinutes))
            .Field("Critical alerts ignore quiet hours", rule.QuietIgnoredForCritical, input.QuietIgnoredForCritical)
            .Field("Escalate after (minutes)", rule.EscalateAfterMinutes, input.EscalateAfterMinutes);
        foreach (var definition in AlertRuleKinds.Find(rule.Kind)!.Parameters)
        {
            changes.Field(definition.Label, oldParameters.GetValueOrDefault(definition.Key, definition.Default), newParameters[definition.Key]);
        }

        var wantedEscalationIds = WantedEscalationIds(input);
        var escalationNames = await DestinationNamesAsync(context, rule.EscalationDestinations.Select(link => link.AlertDestinationId).Concat(wantedEscalationIds), cancellationToken).ConfigureAwait(false);
        changes.Set("Escalation destinations",
            rule.EscalationDestinations.Select(link => escalationNames.GetValueOrDefault(link.AlertDestinationId, $"Destination {link.AlertDestinationId}")),
            wantedEscalationIds.Select(id => escalationNames.GetValueOrDefault(id, $"Destination {id}")));

        var wantedDestinationIds = WantedDestinationIds(input);
        var destinationNames = await DestinationNamesAsync(context, rule.Destinations.Select(link => link.AlertDestinationId).Concat(wantedDestinationIds), cancellationToken).ConfigureAwait(false);
        changes.Set("Destinations",
            DestinationLabels(rule.DestinationMode, rule.Destinations.Select(link => link.AlertDestinationId), destinationNames),
            DestinationLabels(input.DestinationMode, wantedDestinationIds, destinationNames));

        var wantedTicketPsas = WantedTicketPsas(input);
        changes.Set("Ticket PSAs",
            rule.TicketPsaMode == AlertTicketPsaMode.All
                ? ["All PSAs"]
                : rule.TicketPsas.Select(link => link.Psa.DisplayName()),
            input.TicketPsaMode == AlertTicketPsaMode.All
                ? ["All PSAs"]
                : wantedTicketPsas.Select(psa => psa.DisplayName()));

        changes.Set("Scope", rule.Scope.Select(entry => Describe(entry.Target, entry.TargetId, entry.Exclude, names)), input.Scope.Select(entry => Describe(entry.Target, entry.TargetId, entry.Exclude, names)));
        if (!changes.Any)
        {
            return;
        }

        rule.Name = input.Name.Trim();
        rule.Enabled = input.Enabled;
        rule.Severity = input.Severity;
        rule.StopProcessing = input.StopProcessing;
        rule.CooldownMinutes = input.CooldownMinutes;
        rule.AutoCloseDays = input.AutoCloseDays;
        rule.MinimumDomainAgeDays = input.MinimumDomainAgeDays;
        rule.ShowOnDashboard = input.ShowOnDashboard;
        rule.ParametersJson = JsonSerializer.Serialize(newParameters);
        rule.TicketMode = input.TicketMode;
        rule.TicketPsaMode = input.TicketPsaMode;
        rule.TicketTrigger = input.TicketTrigger;
        rule.TicketDelayMinutes = input.TicketTrigger == AlertTicketTrigger.Delay ? input.TicketDelayMinutes : null;
        rule.TicketOverridesJson = input.TicketOverrides is null ? null : JsonSerializer.Serialize(input.TicketOverrides);
        rule.TicketPolicyJson = input.TicketPolicy is null ? null : JsonSerializer.Serialize(input.TicketPolicy);
        rule.DestinationMode = input.DestinationMode;
        rule.QuietMode = input.QuietMode;
        rule.QuietStartMinutes = input.QuietStartMinutes;
        rule.QuietEndMinutes = input.QuietEndMinutes;
        rule.QuietIgnoredForCritical = input.QuietIgnoredForCritical;
        rule.EscalateAfterMinutes = input.EscalateAfterMinutes;
        ReplaceEscalationDestinations(rule, wantedEscalationIds);
        ReplaceDestinations(rule, wantedDestinationIds);
        ReplaceTicketPsas(rule, wantedTicketPsas);
        ReplaceScope(rule, input.Scope);

        AuditLog.Record(context, actor, AuditActions.AlertRuleChanged, AuditTarget.For(rule), $"Changed the alert rule '{rule.Name}'", changes);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a rule you made. A default rule can be switched off or reset but not deleted. The alerts it raised stay, with
    /// no rule.</summary>
    public static async Task DeleteAsync(DotMarcDbContext context, AuditActor actor, int ruleId, CancellationToken cancellationToken = default)
    {
        var rule = await LoadAsync(context, ruleId, cancellationToken).ConfigureAwait(false);
        if (rule.DefaultKey is not null)
        {
            throw new AlertRuleValidationException([$"The default rule '{rule.Name}' can't be deleted. Switch it off, or reset it to its default values."]);
        }

        AuditLog.Record(context, actor, AuditActions.AlertRuleDeleted, AuditTarget.For(rule), $"Deleted the alert rule '{rule.Name}'");
        context.AlertRules.Remove(rule);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves a rule one place earlier (direction -1) or later (+1) among the rules of its kind. At either end it does
    /// nothing. Rules that somehow share a position are renumbered first, so the order is always unambiguous.</summary>
    public static async Task MoveAsync(DotMarcDbContext context, AuditActor actor, int ruleId, int direction, CancellationToken cancellationToken = default)
    {
        var rule = await LoadAsync(context, ruleId, cancellationToken).ConfigureAwait(false);
        var siblings = await context.AlertRules.Where(candidate => candidate.Kind == rule.Kind)
            .OrderBy(candidate => candidate.Position).ThenBy(candidate => candidate.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var index = siblings.FindIndex(candidate => candidate.Id == rule.Id);
        var target = index + Math.Sign(direction);
        if (direction == 0 || target < 0 || target >= siblings.Count)
        {
            return;
        }

        if (siblings.Select(candidate => candidate.Position).Distinct().Count() != siblings.Count)
        {
            for (var position = 0; position < siblings.Count; position++)
            {
                siblings[position].Position = (position + 1) * PositionStep;
            }
        }

        (siblings[index].Position, siblings[target].Position) = (siblings[target].Position, siblings[index].Position);

        var changes = new AuditChanges().Field("Order", index + 1, target + 1);
        AuditLog.Record(context, actor, AuditActions.AlertRuleMoved, AuditTarget.For(rule), $"Moved the alert rule '{rule.Name}' {(direction < 0 ? "earlier" : "later")}", changes);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Puts a default rule back to what dotMARC ships: its name, severity, switched on (or off, for the metric kinds), stopping processing, no cooldown or
    /// auto-close override, no scope, and every parameter at its default. Its place in the order stays.</summary>
    public static async Task ResetToDefaultAsync(DotMarcDbContext context, AuditActor actor, int ruleId, CancellationToken cancellationToken = default)
    {
        var rule = await LoadAsync(context, ruleId, cancellationToken).ConfigureAwait(false);
        if (rule.DefaultKey is null)
        {
            throw new AlertRuleValidationException([$"'{rule.Name}' is not a default rule, so there are no default values to go back to."]);
        }

        var kind = AlertRuleKinds.Find(rule.Kind)!;
        var shipped = new AlertRuleInput(kind.DisplayName, Enabled: kind.EnabledByDefault, kind.DefaultSeverity, StopProcessing: true, CooldownMinutes: null, AutoCloseDays: null,
            kind.Parameters.ToDictionary(definition => definition.Key, definition => definition.Default), [],
            ShowOnDashboard: kind.Key == AlertTypes.PsaConnectionLost);
        var oldParameters = ParseParameters(rule.ParametersJson);
        var oldDestinationIds = rule.Destinations.Select(link => link.AlertDestinationId).ToList();
        var resetNames = await DestinationNamesAsync(context, oldDestinationIds, cancellationToken).ConfigureAwait(false);
        var names = await ScopeNamesAsync(context, rule.Scope.Select(entry => (entry.Target, entry.TargetId)), cancellationToken).ConfigureAwait(false);
        var changes = new AuditChanges()
            .Field("Name", rule.Name, shipped.Name)
            .Field("Enabled", rule.Enabled, shipped.Enabled)
            .Field("Severity", rule.Severity, shipped.Severity)
            .Field("Stop processing", rule.StopProcessing, shipped.StopProcessing)
            .Field("Cooldown (minutes)", rule.CooldownMinutes, shipped.CooldownMinutes)
            .Field("Close after (days)", rule.AutoCloseDays, shipped.AutoCloseDays)
            .Field("Minimum domain age (days)", rule.MinimumDomainAgeDays, (int?)null)
            .Field("Show on dashboard", rule.ShowOnDashboard, shipped.ShowOnDashboard)
            .Field("Ticket mode", rule.TicketMode.ToString(), AlertTicketMode.FollowRules.ToString())
            .Field("Ticket PSA mode", rule.TicketPsaMode.ToString(), AlertTicketPsaMode.All.ToString())
            .Field("Ticket timing", rule.TicketTrigger.ToString(), AlertTicketTrigger.Immediate.ToString())
            .Field("Ticket delay (minutes)", rule.TicketDelayMinutes, (int?)null)
            .Field("Ticket provider overrides", rule.TicketOverridesJson, (string?)null)
            .Field("Ticket policy overrides", rule.TicketPolicyJson, (string?)null)
            .Set("Destinations", DestinationLabels(rule.DestinationMode, oldDestinationIds, resetNames), DestinationLabels(AlertDestinationMode.All, [], resetNames))
            .Set("Ticket PSAs", rule.TicketPsaMode == AlertTicketPsaMode.All ? ["All PSAs"] : rule.TicketPsas.Select(link => link.Psa.DisplayName()), ["All PSAs"])
            .Field("Quiet mode", rule.QuietMode.ToString(), AlertQuietMode.Off.ToString())
            .Field("Quiet hours", QuietWindowText(rule.QuietMode, rule.QuietStartMinutes, rule.QuietEndMinutes), QuietWindowText(AlertQuietMode.Off, null, null))
            .Field("Critical alerts ignore quiet hours", rule.QuietIgnoredForCritical, true)
            .Field("Escalate after (minutes)", rule.EscalateAfterMinutes, (int?)null);
        foreach (var definition in kind.Parameters)
        {
            changes.Field(definition.Label, oldParameters.GetValueOrDefault(definition.Key, definition.Default), definition.Default);
        }

        changes.Set("Scope", rule.Scope.Select(entry => Describe(entry.Target, entry.TargetId, entry.Exclude, names)), []);

        rule.Name = shipped.Name;
        rule.Enabled = shipped.Enabled;
        rule.Severity = shipped.Severity;
        rule.StopProcessing = true;
        rule.CooldownMinutes = null;
        rule.AutoCloseDays = null;
        rule.MinimumDomainAgeDays = null;
        rule.ShowOnDashboard = shipped.ShowOnDashboard;
        rule.ParametersJson = JsonSerializer.Serialize(shipped.Parameters);
        rule.TicketMode = AlertTicketMode.FollowRules;
        rule.TicketPsaMode = AlertTicketPsaMode.All;
        rule.TicketTrigger = AlertTicketTrigger.Immediate;
        rule.TicketDelayMinutes = null;
        rule.TicketOverridesJson = null;
        rule.TicketPolicyJson = null;
        rule.DestinationMode = AlertDestinationMode.All;
        (rule.QuietMode, rule.QuietStartMinutes, rule.QuietEndMinutes, rule.QuietIgnoredForCritical, rule.EscalateAfterMinutes) = (AlertQuietMode.Off, null, null, true, null);
        ReplaceEscalationDestinations(rule, []);
        ReplaceDestinations(rule, []);
        ReplaceTicketPsas(rule, []);
        ReplaceScope(rule, []);

        AuditLog.Record(context, actor, AuditActions.AlertRuleReset, AuditTarget.For(rule), $"Reset the alert rule '{rule.Name}' to its default values", changes);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes scope entries that point at a group, tag or domain that no longer exists, auditing each rule it cleans.
    /// Returns how many entries it removed.</summary>
    public static async Task<int> PruneDeadScopeAsync(DotMarcDbContext context, AuditActor actor, CancellationToken cancellationToken = default)
    {
        var dead = await FindDeadScopeAsync(context, tracked: true, cancellationToken).ConfigureAwait(false);
        if (dead.Count == 0)
        {
            return 0;
        }

        foreach (var ruleGroup in dead.GroupBy(entry => entry.AlertRuleId))
        {
            var rule = await context.AlertRules.AsNoTracking().SingleAsync(candidate => candidate.Id == ruleGroup.Key, cancellationToken).ConfigureAwait(false);
            var removed = ruleGroup.Select(entry => Describe(entry.Target, entry.TargetId, entry.Exclude, new Dictionary<(AlertRuleScopeTarget, int), string>())).ToList();
            AuditLog.Record(context, actor, AuditActions.AlertRuleScopePruned, AuditTarget.For(rule),
                $"Removed {removed.Count} scope {(removed.Count == 1 ? "entry" : "entries")} from the alert rule '{rule.Name}' for things that no longer exist",
                new AuditChanges().Set("Scope", removed, []));
        }

        context.AlertRuleScopeEntries.RemoveRange(dead);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return dead.Count;
    }

    /// <summary>The scope entries that point at something that no longer exists. A read: it changes nothing.</summary>
    public static async Task<IReadOnlyList<AlertRuleScopeEntry>> ListDeadScopeAsync(DotMarcDbContext context, CancellationToken cancellationToken = default) =>
        await FindDeadScopeAsync(context, tracked: false, cancellationToken).ConfigureAwait(false);

    private static async Task<List<AlertRuleScopeEntry>> FindDeadScopeAsync(DotMarcDbContext context, bool tracked, CancellationToken cancellationToken)
    {
        var query = tracked ? context.AlertRuleScopeEntries.AsQueryable() : context.AlertRuleScopeEntries.AsNoTracking();
        var entries = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        var liveGroups = (await context.Groups.AsNoTracking().Select(group => group.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var liveTags = (await context.Tags.AsNoTracking().Select(tag => tag.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var liveDomains = (await context.Domains.AsNoTracking().Select(domain => domain.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        return entries.Where(entry => entry.Target switch
        {
            AlertRuleScopeTarget.Group => !liveGroups.Contains(entry.TargetId),
            AlertRuleScopeTarget.Tag => !liveTags.Contains(entry.TargetId),
            _ => !liveDomains.Contains(entry.TargetId)
        }).ToList();
    }

    private static async Task<AlertRule> LoadAsync(DotMarcDbContext context, int ruleId, CancellationToken cancellationToken) =>
        await context.AlertRules.Include(rule => rule.Scope).Include(rule => rule.Destinations).Include(rule => rule.EscalationDestinations).Include(rule => rule.TicketPsas).AsSplitQuery().SingleOrDefaultAsync(rule => rule.Id == ruleId, cancellationToken).ConfigureAwait(false)
        ?? throw new AlertRuleValidationException(["That alert rule no longer exists."]);

    private static async Task AddDuplicateNameProblemAsync(DotMarcDbContext context, string kind, string name, int? exceptRuleId, List<string> problems, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || AlertRuleKinds.Find(kind) is null)
        {
            return;
        }

        var lowered = name.Trim().ToLower();
        if (await context.AlertRules.AnyAsync(rule => rule.Kind == kind && rule.Id != exceptRuleId && rule.Name.ToLower() == lowered, cancellationToken).ConfigureAwait(false))
        {
            problems.Add("Another rule for this kind of alert already has that name.");
        }
    }

    /// <summary>Every parameter the kind defines, with the value given or else the default, so a stored rule is always explicit.</summary>
    private static Dictionary<string, string> FullParameters(string kind, IReadOnlyDictionary<string, string> given) =>
        AlertRuleKinds.Find(kind)!.Parameters.ToDictionary(definition => definition.Key, definition => given.TryGetValue(definition.Key, out var value) ? value : definition.Default);

    private static Dictionary<string, string> ParseParameters(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Makes the rule's scope match the wanted entries, adding and removing only the difference (so an entry that stays is
    /// never deleted and re-added, which the unique index would not like).</summary>
    /// <summary>The destinations the rule keeps: the ones chosen when it is in Selected mode, none otherwise.</summary>
    private static List<int> WantedDestinationIds(AlertRuleInput input) =>
        input.DestinationMode == AlertDestinationMode.Selected ? [.. (input.DestinationIds ?? []).Distinct()] : [];

    private static List<DotMarc.Psa.PsaKind> WantedTicketPsas(AlertRuleInput input) =>
        input.TicketPsaMode == AlertTicketPsaMode.Selected ? [.. (input.TicketPsaIds ?? []).Distinct()] : [];

    /// <summary>The destinations a rule escalates to: the ones ticked, and only while it has an escalation time.</summary>
    private static List<int> WantedEscalationIds(AlertRuleInput input) =>
        input.EscalateAfterMinutes is not null ? [.. (input.EscalationDestinationIds ?? []).Distinct()] : [];

    private static async Task AddUnknownEscalationProblemAsync(DotMarcDbContext context, AlertRuleInput input, List<string> problems, CancellationToken cancellationToken)
    {
        var wanted = WantedEscalationIds(input);
        if (wanted.Count == 0)
        {
            return;
        }

        var known = await context.AlertDestinations.AsNoTracking().Where(destination => wanted.Contains(destination.Id)).CountAsync(cancellationToken).ConfigureAwait(false);
        if (known != wanted.Count)
        {
            problems.Add("A destination you chose to escalate to no longer exists. Reload the page and choose again.");
        }
    }

    private static async Task AddUnknownTicketGroupsProblemAsync(DotMarcDbContext context, AlertRuleInput input, string? oldPolicy, List<string> problems, CancellationToken cancellationToken)
    {
        var oldGroups = oldPolicy is null ? [] : JsonSerializer.Deserialize<AlertTicketPolicyOverrides>(oldPolicy)!.Groups.Keys.ToHashSet();
        var added = input.TicketPolicy?.Groups?.Keys.Where(id => !oldGroups.Contains(id)).ToList() ?? [];
        if (added.Count > 0 && await context.Groups.AsNoTracking().CountAsync(group => added.Contains(group.Id), cancellationToken).ConfigureAwait(false) != added.Count)
        {
            problems.Add("A group chosen for ticket policy no longer exists. Reload the page and choose again.");
        }
    }

    private static string QuietWindowText(AlertQuietMode mode, int? start, int? end) =>
        mode == AlertQuietMode.Off || start is null || end is null
            ? "None"
            : $"{AlertRulePresentation.ClockTime(start.Value)} to {AlertRulePresentation.ClockTime(end.Value)}";

    private static void ReplaceEscalationDestinations(AlertRule rule, IReadOnlyCollection<int> wanted)
    {
        foreach (var link in rule.EscalationDestinations.Where(link => !wanted.Contains(link.AlertDestinationId)).ToList())
        {
            rule.EscalationDestinations.Remove(link);
        }

        foreach (var id in wanted.Where(id => !rule.EscalationDestinations.Any(link => link.AlertDestinationId == id)))
        {
            rule.EscalationDestinations.Add(new AlertRuleEscalationDestination { AlertDestinationId = id });
        }
    }

    private static async Task AddUnknownDestinationProblemAsync(DotMarcDbContext context, AlertRuleInput input, List<string> problems, CancellationToken cancellationToken)
    {
        var wanted = WantedDestinationIds(input);
        if (wanted.Count == 0)
        {
            return;
        }

        var known = await context.AlertDestinations.AsNoTracking().Where(destination => wanted.Contains(destination.Id)).CountAsync(cancellationToken).ConfigureAwait(false);
        if (known != wanted.Count)
        {
            problems.Add("A destination you chose no longer exists. Reload the page and choose again.");
        }
    }

    private static async Task<Dictionary<int, string>> DestinationNamesAsync(DotMarcDbContext context, IEnumerable<int> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct().ToList();
        return await context.AlertDestinations.AsNoTracking().Where(destination => wanted.Contains(destination.Id))
            .ToDictionaryAsync(destination => destination.Id, destination => destination.Name, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>How a rule's destinations read in the audit log: "All destinations", "None", or the chosen names. Never a URL.</summary>
    private static IEnumerable<string> DestinationLabels(AlertDestinationMode mode, IEnumerable<int> ids, IReadOnlyDictionary<int, string> names)
    {
        if (mode == AlertDestinationMode.All)
        {
            return ["All destinations"];
        }

        var chosen = ids.Select(id => names.GetValueOrDefault(id, $"Destination {id}")).ToList();
        return chosen.Count == 0 ? ["None"] : chosen;
    }

    private static void ReplaceDestinations(AlertRule rule, IReadOnlyCollection<int> wanted)
    {
        foreach (var link in rule.Destinations.Where(link => !wanted.Contains(link.AlertDestinationId)).ToList())
        {
            rule.Destinations.Remove(link);
        }

        foreach (var id in wanted.Where(id => !rule.Destinations.Any(link => link.AlertDestinationId == id)))
        {
            rule.Destinations.Add(new AlertRuleDestination { AlertDestinationId = id });
        }
    }

    private static void ReplaceTicketPsas(AlertRule rule, IReadOnlyCollection<DotMarc.Psa.PsaKind> wanted)
    {
        foreach (var link in rule.TicketPsas.Where(link => !wanted.Contains(link.Psa)).ToList())
        {
            rule.TicketPsas.Remove(link);
        }

        foreach (var psa in wanted.Where(psa => !rule.TicketPsas.Any(link => link.Psa == psa)))
        {
            rule.TicketPsas.Add(new AlertRulePsa { Psa = psa });
        }
    }

    private static void ReplaceScope(AlertRule rule, IReadOnlyList<AlertRuleScopeInput> wanted)
    {
        foreach (var entry in rule.Scope.Where(entry => !wanted.Any(candidate => Same(entry, candidate))).ToList())
        {
            rule.Scope.Remove(entry);
        }

        foreach (var entry in wanted.Where(candidate => !rule.Scope.Any(existing => Same(existing, candidate))))
        {
            rule.Scope.Add(new AlertRuleScopeEntry { Target = entry.Target, TargetId = entry.TargetId, Exclude = entry.Exclude });
        }
    }

    private static bool Same(AlertRuleScopeEntry entry, AlertRuleScopeInput candidate) =>
        (entry.Target, entry.TargetId, entry.Exclude) == (candidate.Target, candidate.TargetId, candidate.Exclude);

    private static async Task<Dictionary<(AlertRuleScopeTarget, int), string>> ScopeNamesAsync(
        DotMarcDbContext context, IEnumerable<(AlertRuleScopeTarget Target, int TargetId)> targets, CancellationToken cancellationToken)
    {
        var wanted = targets.Distinct().ToList();
        var names = new Dictionary<(AlertRuleScopeTarget, int), string>();
        var groupIds = wanted.Where(target => target.Target == AlertRuleScopeTarget.Group).Select(target => target.TargetId).ToList();
        var tagIds = wanted.Where(target => target.Target == AlertRuleScopeTarget.Tag).Select(target => target.TargetId).ToList();
        var domainIds = wanted.Where(target => target.Target == AlertRuleScopeTarget.Domain).Select(target => target.TargetId).ToList();
        foreach (var group in await context.Groups.AsNoTracking().Where(group => groupIds.Contains(group.Id)).Select(group => new { group.Id, group.Name }).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            names[(AlertRuleScopeTarget.Group, group.Id)] = group.Name;
        }

        foreach (var tag in await context.Tags.AsNoTracking().Where(tag => tagIds.Contains(tag.Id)).Select(tag => new { tag.Id, tag.Name, tag.SystemIntentProfile }).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            names[(AlertRuleScopeTarget.Tag, tag.Id)] = tag.Name + (tag.SystemIntentProfile is null ? "" : " (intent)");
        }

        foreach (var domain in await context.Domains.AsNoTracking().Where(domain => domainIds.Contains(domain.Id)).Select(domain => new { domain.Id, domain.Name }).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            names[(AlertRuleScopeTarget.Domain, domain.Id)] = domain.Name;
        }

        return names;
    }

    private static string Describe(AlertRuleScopeTarget target, int targetId, bool exclude, IReadOnlyDictionary<(AlertRuleScopeTarget, int), string> names)
    {
        var name = names.TryGetValue((target, targetId), out var found) ? found : $"#{targetId.ToString(CultureInfo.InvariantCulture)} (gone)";
        return $"{(exclude ? "except" : "include")} {target.ToString().ToLowerInvariant()} {name}";
    }
}
