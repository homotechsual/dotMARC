using DotMarc.Data;
using DotMarc.Demo;
using DotMarc.Notifications;
using DotMarc.Psa.Autotask;
using DotMarc.Psa.ConnectWise;
using DotMarc.Psa.NinjaOne;
using DotMarc.Psa.SuperOps;
using Microsoft.Extensions.Options;

namespace DotMarc.Psa;

/// <summary>Checks changed ticket fields against the PSA's current choices before an editor saves them.</summary>
public sealed class PsaTicketOverrideValidator(
    IHaloPsaClient halo,
    IConnectWiseClient connectWise,
    IAutotaskClient autotask,
    INinjaOneClient ninjaOne,
    ISuperOpsClient superOps,
    IOptions<DemoOptions> demo)
{
    public async Task<IReadOnlyList<string>> ProblemsAsync(
        DotMarcDbContext context, PsaTicketOverrides? old, PsaTicketOverrides? wanted, CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        static bool Changed<T>(T? value, T? previous) => value is not null && !EqualityComparer<T>.Default.Equals(value, previous);
        if (demo.Value.Enabled &&
            (Changed(wanted?.Halo?.TicketTypeId, old?.Halo?.TicketTypeId) ||
             Changed(wanted?.Halo?.PriorityId, old?.Halo?.PriorityId) ||
             Changed(wanted?.Halo?.AgentId, old?.Halo?.AgentId) ||
             Changed(wanted?.ConnectWise?.StatusId, old?.ConnectWise?.StatusId) ||
             Changed(wanted?.ConnectWise?.TypeId, old?.ConnectWise?.TypeId) ||
             Changed(wanted?.ConnectWise?.PriorityId, old?.ConnectWise?.PriorityId) ||
             Changed(wanted?.Autotask?.QueueId, old?.Autotask?.QueueId) ||
             Changed(wanted?.Autotask?.TicketTypeId, old?.Autotask?.TicketTypeId) ||
             Changed(wanted?.Autotask?.IssueTypeId, old?.Autotask?.IssueTypeId) ||
             Changed(wanted?.Autotask?.PriorityId, old?.Autotask?.PriorityId) ||
             Changed(wanted?.NinjaOne?.TicketFormId, old?.NinjaOne?.TicketFormId) ||
             Changed(wanted?.NinjaOne?.NewStatusId, old?.NinjaOne?.NewStatusId) ||
             Changed(wanted?.SuperOps?.NewStatus, old?.SuperOps?.NewStatus) ||
             Changed(wanted?.SuperOps?.Priority, old?.SuperOps?.Priority) ||
             Changed(wanted?.SuperOps?.Urgency, old?.SuperOps?.Urgency) ||
             Changed(wanted?.SuperOps?.Category, old?.SuperOps?.Category)))
        {
            return ["Demo mode does not contact PSAs, so it cannot validate changed ticket picklist fields."];
        }
        void CheckId(int? value, IEnumerable<int> ids, string field)
        {
            if (value is { } id && !ids.Contains(id)) problems.Add($"{field} is not available in the PSA.");
        }
        void CheckName(string? value, IEnumerable<string> names, string field)
        {
            if (value is not null && !names.Contains(value, StringComparer.OrdinalIgnoreCase)) problems.Add($"{field} is not available in the PSA.");
        }

        if (wanted?.Halo is { } h && h != old?.Halo)
        {
            var settings = await HaloPsaSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
            if (Changed(h.TicketTypeId, old?.Halo?.TicketTypeId))
                CheckId(h.TicketTypeId, (await halo.ListTicketTypesAsync(settings, cancellationToken).ConfigureAwait(false)).Select(x => x.Id), "HaloPSA ticket type");
            if (Changed(h.PriorityId, old?.Halo?.PriorityId))
                CheckId(h.PriorityId, (await halo.ListPrioritiesAsync(settings, cancellationToken).ConfigureAwait(false)).Select(x => x.Id), "HaloPSA priority");
            if (Changed(h.AgentId, old?.Halo?.AgentId))
                CheckId(h.AgentId, (await halo.ListAgentsAsync(settings, cancellationToken).ConfigureAwait(false)).Select(x => x.Id), "HaloPSA agent");
        }

        if (wanted?.ConnectWise is { } c && c != old?.ConnectWise)
        {
            var settings = await ConnectWiseSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
            if (Changed(c.StatusId, old?.ConnectWise?.StatusId) || Changed(c.TypeId, old?.ConnectWise?.TypeId))
            {
                if (settings.BoardId is not { } board)
                    problems.Add("Choose a ConnectWise board in PSA settings before setting a ticket status or type.");
                else
                {
                    if (Changed(c.StatusId, old?.ConnectWise?.StatusId))
                    {
                        var statuses = await connectWise.ListBoardStatusesAsync(settings, board, cancellationToken).ConfigureAwait(false);
                        CheckId(c.StatusId, statuses.Select(x => x.Id), "ConnectWise status");
                        var status = statuses.FirstOrDefault(x => x.Id == c.StatusId);
                        if (status is { ClosedStatus: true }) problems.Add("ConnectWise new ticket status cannot be closed.");
                        if (status is { ClosedStatus: null }) problems.Add("ConnectWise did not say whether the new ticket status is closed.");
                        if (c.StatusId == settings.ClosedStatusId) problems.Add("ConnectWise new ticket status cannot be the configured closed status.");
                    }
                    if (Changed(c.TypeId, old?.ConnectWise?.TypeId))
                        CheckId(c.TypeId, (await connectWise.ListBoardTypesAsync(settings, board, cancellationToken).ConfigureAwait(false)).Select(x => x.Id), "ConnectWise type");
                }
            }
            if (Changed(c.PriorityId, old?.ConnectWise?.PriorityId))
                CheckId(c.PriorityId, (await connectWise.ListPrioritiesAsync(settings, cancellationToken).ConfigureAwait(false)).Select(x => x.Id), "ConnectWise priority");
        }

        if (wanted?.Autotask is { } a && a != old?.Autotask &&
            (Changed(a.QueueId, old?.Autotask?.QueueId) || Changed(a.TicketTypeId, old?.Autotask?.TicketTypeId) ||
             Changed(a.IssueTypeId, old?.Autotask?.IssueTypeId) || Changed(a.PriorityId, old?.Autotask?.PriorityId)))
        {
            var settings = await AutotaskSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
            var options = await autotask.GetTicketPicklistsAsync(settings, cancellationToken).ConfigureAwait(false);
            if (Changed(a.QueueId, old?.Autotask?.QueueId)) CheckId(a.QueueId, options.Queues.Select(x => x.Id), "Autotask queue");
            if (Changed(a.TicketTypeId, old?.Autotask?.TicketTypeId)) CheckId(a.TicketTypeId, options.TicketTypes.Select(x => x.Id), "Autotask ticket type");
            if (Changed(a.IssueTypeId, old?.Autotask?.IssueTypeId)) CheckId(a.IssueTypeId, options.IssueTypes.Select(x => x.Id), "Autotask issue type");
            if (Changed(a.PriorityId, old?.Autotask?.PriorityId)) CheckId(a.PriorityId, options.Priorities.Select(x => x.Id), "Autotask priority");
        }

        if (wanted?.NinjaOne is { } n && n != old?.NinjaOne &&
            (Changed(n.TicketFormId, old?.NinjaOne?.TicketFormId) || Changed(n.NewStatusId, old?.NinjaOne?.NewStatusId)))
        {
            var settings = await NinjaOneSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
            if (Changed(n.TicketFormId, old?.NinjaOne?.TicketFormId))
                CheckId(n.TicketFormId, (await ninjaOne.ListTicketFormsAsync(settings, cancellationToken).ConfigureAwait(false)).Select(x => x.Id), "NinjaOne ticket form");
            if (Changed(n.NewStatusId, old?.NinjaOne?.NewStatusId))
            {
                var statuses = await ninjaOne.ListStatusesAsync(settings, cancellationToken).ConfigureAwait(false);
                CheckId(n.NewStatusId, statuses.Select(x => x.StatusId), "NinjaOne status");
                var status = statuses.FirstOrDefault(x => x.StatusId == n.NewStatusId);
                if (status?.ParentId is NinjaOneOptions.ResolvedStatusId or NinjaOneOptions.ClosedStatusId)
                    problems.Add("NinjaOne new ticket status cannot be under resolved or closed.");
            }
        }

        if (wanted?.SuperOps is { } s && s != old?.SuperOps &&
            (Changed(s.NewStatus, old?.SuperOps?.NewStatus) || Changed(s.Priority, old?.SuperOps?.Priority) ||
             Changed(s.Urgency, old?.SuperOps?.Urgency) || Changed(s.Category, old?.SuperOps?.Category)))
        {
            var settings = await SuperOpsSettingsService.GetAsync(context, cancellationToken).ConfigureAwait(false);
            var options = await superOps.GetPicklistsAsync(settings, cancellationToken).ConfigureAwait(false);
            void CheckList(string? value, string? previous, IReadOnlyList<string> list, string key, string field)
            {
                if (!Changed(value, previous)) return;
                if (options.FailedLists?.Contains(key) == true) problems.Add($"SuperOps did not return its {key} list; {field} could not be validated.");
                else CheckName(value, list, field);
            }
            CheckList(s.NewStatus, old?.SuperOps?.NewStatus, options.Statuses, "statuses", "SuperOps status");
            CheckList(s.Priority, old?.SuperOps?.Priority, options.Priorities, "priorities", "SuperOps priority");
            CheckList(s.Urgency, old?.SuperOps?.Urgency, options.Urgencies, "urgencies", "SuperOps urgency");
            CheckList(s.Category, old?.SuperOps?.Category, options.Categories, "categories", "SuperOps category");
            if (Changed(s.NewStatus, old?.SuperOps?.NewStatus) && string.Equals(s.NewStatus, settings.ClosedStatus, StringComparison.OrdinalIgnoreCase))
                problems.Add("SuperOps new ticket status cannot be the configured closed status.");
        }

        return problems;
    }
}
