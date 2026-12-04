using DotMarc.Data;
using DotMarc.Demo;
using DotMarc.Notifications;
using DotMarc.Psa;
using DotMarc.Psa.Autotask;
using DotMarc.Psa.ConnectWise;
using DotMarc.Psa.NinjaOne;
using DotMarc.Psa.SuperOps;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace DotMarc.Tests.Psa;

[Collection("Postgres")]
public sealed class PsaTicketOverrideValidatorTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public async Task InitializeAsync()
    {
        (_connectionString, _cleanup) = await fixture.CreateDatabaseAsync();
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_cleanup is not null) await _cleanup.DisposeAsync();
    }

    private DotMarcDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(_connectionString).Options);

    private static IOptions<DemoOptions> NormalMode() => Options.Create(new DemoOptions());

    [Fact]
    public async Task ConnectWise_ValidatesChangedValuesAgainstConfiguredBoard()
    {
        await using var db = CreateContext();
        var settings = await ConnectWiseSettingsService.GetAsync(db);
        settings.BoardId = 7;
        settings.ClosedStatusId = 2;
        await db.SaveChangesAsync();
        var client = new ConnectWiseChoices();
        var validator = new PsaTicketOverrideValidator(null!, client, null!, null!, null!, NormalMode());
        var wanted = new PsaTicketOverrides { ConnectWise = new() { StatusId = 2, TypeId = 99 } };

        var problems = await validator.ProblemsAsync(db, null, wanted);

        Assert.Equal(7, client.Board);
        Assert.Contains(problems, problem => problem.Contains("configured closed status"));
        Assert.Contains(problems, problem => problem.Contains("status cannot be closed"));
        Assert.Contains(problems, problem => problem.Contains("ConnectWise type"));
        Assert.Empty(await validator.ProblemsAsync(db, wanted, wanted));
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public async Task ConnectWise_AcceptsOpenStatusAndTypeOnConfiguredBoard()
    {
        await using var db = CreateContext();
        var settings = await ConnectWiseSettingsService.GetAsync(db);
        settings.BoardId = 7;
        settings.ClosedStatusId = 2;
        await db.SaveChangesAsync();
        var client = new ConnectWiseChoices();
        var validator = new PsaTicketOverrideValidator(null!, client, null!, null!, null!, NormalMode());

        var problems = await validator.ProblemsAsync(db, null,
            new PsaTicketOverrides { ConnectWise = new() { StatusId = 1, TypeId = 3 } });

        Assert.Empty(problems);
        Assert.Equal(7, client.Board);
    }

    [Fact]
    public async Task NinjaOne_RejectsCustomStatusUnderResolved()
    {
        await using var db = CreateContext();
        var client = new NinjaChoices();
        var validator = new PsaTicketOverrideValidator(null!, null!, null!, client, null!, NormalMode());
        var wanted = new PsaTicketOverrides { NinjaOne = new() { NewStatusId = 42 } };

        var problems = await validator.ProblemsAsync(db, null, wanted);

        Assert.Contains(problems, problem => problem.Contains("under resolved or closed"));
    }

    [Fact]
    public async Task HaloAndAutotask_CheckChangedFieldsAgainstTheirOwnChoices()
    {
        await using var db = CreateContext();
        var validator = new PsaTicketOverrideValidator(new HaloChoices(), null!, new AutotaskChoices(), null!, null!, NormalMode());
        var wanted = new PsaTicketOverrides
        {
            Halo = new() { TicketTypeId = 1, PriorityId = 9 },
            Autotask = new() { QueueId = 2, IssueTypeId = 8 }
        };

        var problems = await validator.ProblemsAsync(db, null, wanted);

        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, problem => problem.Contains("HaloPSA priority"));
        Assert.Contains(problems, problem => problem.Contains("Autotask issue type"));
    }

    [Fact]
    public async Task UnavailablePsa_PropagatesValidationFailure()
    {
        await using var db = CreateContext();
        var settings = await ConnectWiseSettingsService.GetAsync(db);
        settings.BoardId = 7;
        await db.SaveChangesAsync();
        var client = new ConnectWiseChoices { Fail = true };
        var validator = new PsaTicketOverrideValidator(null!, client, null!, null!, null!, NormalMode());

        await Assert.ThrowsAsync<HttpRequestException>(() => validator.ProblemsAsync(db, null,
            new PsaTicketOverrides { ConnectWise = new() { TypeId = 3 } }));
    }

    [Fact]
    public async Task SuperOps_DoesNotTreatAFailedPicklistAsValid()
    {
        await using var db = CreateContext();
        var client = new SuperOpsChoices();
        var validator = new PsaTicketOverrideValidator(null!, null!, null!, null!, client, NormalMode());
        var wanted = new PsaTicketOverrides { SuperOps = new() { Priority = "High", Category = "Missing" } };

        var problems = await validator.ProblemsAsync(db, null, wanted);

        Assert.Contains(problems, problem => problem.Contains("priorities list"));
        Assert.Contains(problems, problem => problem.Contains("SuperOps category"));
    }

    [Fact]
    public async Task DemoMode_DoesNotContactAnyPsa()
    {
        await using var db = CreateContext();
        var client = new ConnectWiseChoices { Fail = true };
        var validator = new PsaTicketOverrideValidator(null!, client, null!, null!, null!,
            Options.Create(new DemoOptions { Enabled = true }));

        var problems = await validator.ProblemsAsync(db, null,
            new PsaTicketOverrides { ConnectWise = new() { TypeId = 3 } });

        Assert.Contains(problems, problem => problem.Contains("Demo mode does not contact PSAs"));
        Assert.Equal(0, client.Calls);
    }

    private sealed class ConnectWiseChoices : IConnectWiseClient
    {
        public int Board { get; private set; }
        public int Calls { get; private set; }
        public bool Fail { get; init; }
        public Task<IReadOnlyList<ConnectWiseBoardStatus>> ListBoardStatusesAsync(ConnectWiseSettings settings, int boardId, CancellationToken cancellationToken = default)
        {
            Board = boardId;
            Calls++;
            return Task.FromResult<IReadOnlyList<ConnectWiseBoardStatus>>([new(1, "Open", false), new(2, "Closed", true)]);
        }
        public Task<IReadOnlyList<PsaOption>> ListBoardTypesAsync(ConnectWiseSettings settings, int boardId, CancellationToken cancellationToken = default)
        {
            Board = boardId;
            Calls++;
            if (Fail) throw new HttpRequestException("Unavailable");
            return Task.FromResult<IReadOnlyList<PsaOption>>([new(3, "Incident")]);
        }
        public Task<IReadOnlyList<PsaCompany>> ListCompaniesAsync(ConnectWiseSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PsaOption>> ListBoardsAsync(ConnectWiseSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PsaOption>> ListPrioritiesAsync(ConnectWiseSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> CreateTicketAsync(ConnectWiseSettings settings, PsaTicketRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ConnectWiseTicket?> GetTicketAsync(ConnectWiseSettings settings, string ticketId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseTicketAsync(ConnectWiseSettings settings, string ticketId, string note, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class NinjaChoices : INinjaOneClient
    {
        public Task<IReadOnlyList<NinjaOneStatus>> ListStatusesAsync(NinjaOneSettings settings, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<NinjaOneStatus>>([new(42, "Done", null, NinjaOneOptions.ResolvedStatusId)]);
        public Task<IReadOnlyList<PsaCompany>> ListOrganizationsAsync(NinjaOneSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<PsaOption>> ListTicketFormsAsync(NinjaOneSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> CreateTicketAsync(NinjaOneSettings settings, PsaTicketRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<NinjaOneTicket?> GetTicketAsync(NinjaOneSettings settings, string ticketId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task AddCommentAsync(NinjaOneSettings settings, string ticketId, string body, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task ResolveTicketAsync(NinjaOneSettings settings, string ticketId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RefreshConnectionAsync(NinjaOneSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SuperOpsChoices : ISuperOpsClient
    {
        public Task<SuperOpsPicklists> GetPicklistsAsync(SuperOpsSettings settings, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SuperOpsPicklists([], [], [], ["Available"], ["priorities"]));
        public Task<IReadOnlyList<PsaCompany>> ListCompaniesAsync(SuperOpsSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> CreateTicketAsync(SuperOpsSettings settings, PsaTicketRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SuperOpsTicket?> GetTicketAsync(SuperOpsSettings settings, string ticketId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseTicketAsync(SuperOpsSettings settings, string ticketId, string note, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class HaloChoices : IHaloPsaClient
    {
        public Task<IReadOnlyList<HaloTicketType>> ListTicketTypesAsync(HaloPsaSettings settings, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<HaloTicketType>>([new(1, "Incident")]);
        public Task<IReadOnlyList<HaloPriority>> ListPrioritiesAsync(HaloPsaSettings settings, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<HaloPriority>>([new(2, "High")]);
        public Task<IReadOnlyList<HaloClient>> ListClientsAsync(HaloPsaSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<HaloTicketStatus>> ListStatusesAsync(HaloPsaSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<HaloAgent>> ListAgentsAsync(HaloPsaSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> CreateTicketAsync(HaloPsaSettings settings, int haloClientId, string domainName, string alertType, string title, string message, CancellationToken cancellationToken = default, HaloTicketOverrides? overrides = null) => throw new NotSupportedException();
        public Task<int> GetTicketStatusAsync(HaloPsaSettings settings, int ticketId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseTicketAsync(HaloPsaSettings settings, string ticketId, string note, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class AutotaskChoices : IAutotaskClient
    {
        public Task<AutotaskTicketPicklists> GetTicketPicklistsAsync(AutotaskSettings settings, CancellationToken cancellationToken = default) =>
            Task.FromResult(new AutotaskTicketPicklists([new(2, "Support")], [], [new(3, "Issue")], [], []));
        public Task<IReadOnlyList<PsaCompany>> ListCompaniesAsync(AutotaskSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> CreateTicketAsync(AutotaskSettings settings, PsaTicketRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int?> GetTicketStatusAsync(AutotaskSettings settings, string ticketId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CloseTicketAsync(AutotaskSettings settings, string ticketId, string note, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
