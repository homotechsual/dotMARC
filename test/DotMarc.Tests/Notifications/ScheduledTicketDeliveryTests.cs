using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Psa;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotMarc.Tests.Notifications;

[Collection("Postgres")]
public sealed class ScheduledTicketDeliveryTests(PostgresContainerFixture fixture) : IAsyncLifetime
{
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;
    private readonly FixedTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly FakePsaProvider _provider = new(PsaKind.HaloPsa);
    private readonly FakeAlertWebhookClient _webhook = new();

    public async Task InitializeAsync()
    {
        (_connectionString, _cleanup) = await fixture.CreateDatabaseAsync();
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
        db.Domains.Add(new Domain
        {
            Name = "delay.example", IsMonitored = true, FirstSeenUtc = DateTimeOffset.UtcNow.AddDays(-30),
            LastReportReceivedUtc = DateTimeOffset.UtcNow.AddDays(-10),
            PsaCompanyLinks = [PsaTestSupport.HaloLink("7")]
        });
        await db.SaveChangesAsync();
        await AlertRuleSeeder.EnsureDefaultPackAsync(db, CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        if (_cleanup is not null) await _cleanup.DisposeAsync();
    }

    private DotMarcDbContext CreateContext() => new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(_connectionString).Options);
    private PsaTicketService TicketService() => new([_provider], NullLogger<PsaTicketService>.Instance);
    private AlertingService Service() => new(new FakeDbContextFactory(_connectionString), _webhook, TicketService(), NullLogger<AlertingService>.Instance, _clock);

    private async Task ConfigureAsync(AlertTicketTrigger trigger, int? delay = null, int? escalation = null, int? cooldown = null)
    {
        await AlertRuleTestSupport.EditDefaultRuleAsync(_connectionString, AlertTypes.MissedReport, rule =>
        {
            rule.TicketMode = AlertTicketMode.Always;
            rule.TicketTrigger = trigger;
            rule.TicketDelayMinutes = delay;
            rule.EscalateAfterMinutes = escalation;
            rule.CooldownMinutes = cooldown;
        });
    }

    private async Task<List<AlertEvent>> AlertsAsync()
    {
        await using var db = CreateContext();
        return await db.AlertEvents.AsNoTracking().Include(alert => alert.TicketDelivery)
            .Where(alert => alert.AlertType == AlertTypes.MissedReport).OrderBy(alert => alert.Id).ToListAsync();
    }

    [Fact]
    public async Task DelayStartsAtCreation_AndRepeatedEvaluationsOpenOnlyOneTicket()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 30, cooldown: 5);
        await Service().CheckPinnedDomainsAsync();
        Assert.Single(_webhook.Destinations);
        Assert.Equal(AlertTicketDeliveryState.Pending, Assert.Single(await AlertsAsync()).TicketDelivery!.State);
        _clock.Advance(TimeSpan.FromMinutes(29));
        await Service().CheckPinnedDomainsAsync();
        Assert.Empty(_provider.Created);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Service().CheckPinnedDomainsAsync();
        await Service().CheckPinnedDomainsAsync();
        Assert.Single(_provider.Created);
        Assert.Contains(await AlertsAsync(), alert => alert.TicketDelivery!.State == AlertTicketDeliveryState.Completed);
    }

    [Fact]
    public async Task ResolvingBeforeDelay_CancelsEveryCopy()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 30, cooldown: 5);
        await Service().CheckPinnedDomainsAsync();
        _clock.Advance(TimeSpan.FromMinutes(6));
        await Service().CheckPinnedDomainsAsync();
        await using (var db = CreateContext())
        {
            (await db.Domains.SingleAsync()).LastReportReceivedUtc = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        _clock.Advance(TimeSpan.FromMinutes(30));
        await Service().CheckPinnedDomainsAsync();
        Assert.Empty(_provider.Created);
        Assert.All(await AlertsAsync(), alert => Assert.True(alert.IsResolved));
    }

    [Fact]
    public async Task EscalationTriggerWaitsForEscalation()
    {
        await ConfigureAsync(AlertTicketTrigger.Escalation, escalation: 30);
        await Service().CheckPinnedDomainsAsync();
        _clock.Advance(TimeSpan.FromMinutes(29));
        await Service().CheckPinnedDomainsAsync();
        Assert.Empty(_provider.Created);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Service().CheckPinnedDomainsAsync();
        var alert = Assert.Single(await AlertsAsync());
        Assert.NotNull(alert.EscalatedUtc);
        Assert.Equal(AlertTicketDeliveryState.Completed, alert.TicketDelivery!.State);
        Assert.Single(_provider.Created);
    }

    [Fact]
    public async Task EscalationTicketWaitsForHeldNotification()
    {
        await ConfigureAsync(AlertTicketTrigger.Escalation, escalation: 30);
        var minute = _clock.GetUtcNow().Hour * 60 + _clock.GetUtcNow().Minute;
        await AlertRuleTestSupport.EditDefaultRuleAsync(_connectionString, AlertTypes.MissedReport, rule =>
        {
            rule.QuietMode = AlertQuietMode.Hold;
            rule.QuietStartMinutes = (minute + 1380) % 1440;
            rule.QuietEndMinutes = (minute + 60) % 1440;
        });
        await Service().CheckPinnedDomainsAsync();
        _clock.Advance(TimeSpan.FromMinutes(40));
        await Service().CheckPinnedDomainsAsync();
        Assert.Null(Assert.Single(await AlertsAsync()).NotifiedUtc);
        Assert.Empty(_provider.Created);

        await AlertRuleTestSupport.EditDefaultRuleAsync(_connectionString, AlertTypes.MissedReport, rule => rule.QuietMode = AlertQuietMode.Off);
        await Service().CheckPinnedDomainsAsync();
        _clock.Advance(TimeSpan.FromMinutes(30));
        await Service().CheckPinnedDomainsAsync();
        Assert.Single(_provider.Created);
    }

    [Fact]
    public async Task CurrentTicketPolicyIsAppliedWhenDelayExpires()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 1);
        await Service().CheckPinnedDomainsAsync();
        await AlertRuleTestSupport.EditDefaultRuleAsync(_connectionString, AlertTypes.MissedReport, rule => rule.TicketMode = AlertTicketMode.Never);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Service().CheckPinnedDomainsAsync();
        Assert.Empty(_provider.Created);
        Assert.Equal(AlertTicketDeliveryState.Completed, Assert.Single(await AlertsAsync()).TicketDelivery!.State);
    }

    [Fact]
    public async Task RemovingEscalationMarksWaitingDeliveryFailed()
    {
        await ConfigureAsync(AlertTicketTrigger.Escalation, escalation: 30);
        await Service().CheckPinnedDomainsAsync();
        await ConfigureAsync(AlertTicketTrigger.Immediate);
        await Service().CheckPinnedDomainsAsync();
        var delivery = Assert.Single(await AlertsAsync()).TicketDelivery!;
        Assert.Equal(AlertTicketDeliveryState.Failed, delivery.State);
        Assert.Contains("no longer has escalation", delivery.Failure);
        Assert.Empty(_provider.Created);
    }

    [Fact]
    public async Task FailureIsVisibleAndDoesNotRetryForLaterCopies()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 1, cooldown: 1);
        _provider.FailAfterCreate = new HttpRequestException("response lost");
        await Service().CheckPinnedDomainsAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Service().CheckPinnedDomainsAsync();
        Assert.Equal(AlertTicketDeliveryState.Failed, (await AlertsAsync())[0].TicketDelivery!.State);
        _provider.FailAfterCreate = null;
        _clock.Advance(TimeSpan.FromMinutes(2));
        await Service().CheckPinnedDomainsAsync();
        Assert.Single(_provider.Created);
        Assert.All((await AlertsAsync()).Where(alert => alert.CreatedUtc <= _clock.GetUtcNow().AddMinutes(-1)),
            alert => Assert.Equal(AlertTicketDeliveryState.Failed, alert.TicketDelivery!.State));
    }

    [Fact]
    public async Task AFailedPsaDoesNotPreventOtherPsasFromReceivingTheTicket()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 1);
        await using (var db = CreateContext())
        {
            var domain = await db.Domains.Include(item => item.PsaCompanyLinks).SingleAsync();
            domain.PsaCompanyLinks.Add(new PsaCompanyLink { Psa = PsaKind.ConnectWise, CompanyId = "9", CompanyName = "Company 9" });
            await db.SaveChangesAsync();
        }
        var other = new FakePsaProvider(PsaKind.ConnectWise);
        _provider.FailAfterCreate = new HttpRequestException("response lost");
        var service = new AlertingService(new FakeDbContextFactory(_connectionString), _webhook,
            new PsaTicketService([_provider, other], NullLogger<PsaTicketService>.Instance), NullLogger<AlertingService>.Instance, _clock);
        await service.CheckPinnedDomainsAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await service.CheckPinnedDomainsAsync();

        Assert.Single(_provider.Created);
        Assert.Single(other.Created);
        var delivery = Assert.Single(await AlertsAsync()).TicketDelivery!;
        Assert.Equal(AlertTicketDeliveryState.Failed, delivery.State);
        Assert.Contains("HaloPSA", delivery.Failure);
        await using var verify = CreateContext();
        Assert.Equal(PsaKind.ConnectWise, (await verify.AlertTickets.SingleAsync()).Psa);
    }

    [Fact]
    public async Task AcknowledgementBeforeDelayCancelsTicket()
    {
        int id;
        await using (var db = CreateContext())
        {
            var alert = new AlertEvent
            {
                DomainName = "delay.example", AlertType = AlertTypes.DmarcPolicyWeakened, Severity = "Warning",
                Title = "Policy weakened", Message = "m",
                TicketDelivery = new AlertTicketDelivery { Trigger = AlertTicketTrigger.Delay, DueUtc = _clock.GetUtcNow().AddMinutes(1) }
            };
            db.AlertEvents.Add(alert);
            await db.SaveChangesAsync();
            id = alert.Id;
            Assert.Equal(AcknowledgeOutcome.Acknowledged, (await AlertAcknowledgement.AcknowledgeAsync(db, TestActors.Admin, id, TicketService())).Outcome);
        }

        await ScheduledTicketDelivery.DeliverAsync(new FakeDbContextFactory(_connectionString), TicketService(), NullLogger.Instance,
            _clock.GetUtcNow().AddMinutes(2), CancellationToken.None);
        Assert.Empty(_provider.Created);
    }

    [Fact]
    public async Task InterruptedAttemptIsNotRetriedAfterRestart()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 1, cooldown: 1);
        await Service().CheckPinnedDomainsAsync();
        await using (var db = CreateContext())
        {
            (await db.AlertTicketDeliveries.SingleAsync()).State = AlertTicketDeliveryState.Attempting;
            await db.SaveChangesAsync();
        }
        _clock.Advance(TimeSpan.FromMinutes(3));
        await Service().CheckPinnedDomainsAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Service().CheckPinnedDomainsAsync();
        Assert.Empty(_provider.Created);
        Assert.Contains(await AlertsAsync(), alert => alert.TicketDelivery!.State == AlertTicketDeliveryState.Attempting);
        Assert.Contains(await AlertsAsync(), alert => alert.TicketDelivery!.State == AlertTicketDeliveryState.Failed);
    }

    [Fact]
    public async Task ConcurrentDeliveryAttemptsCreateOnlyOneTicket()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 1);
        await Service().CheckPinnedDomainsAsync();
        var id = Assert.Single(await AlertsAsync()).Id;
        var factory = new FakeDbContextFactory(_connectionString);
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            ScheduledTicketDelivery.DeliverOneAsync(factory, TicketService(), NullLogger.Instance, id, CancellationToken.None)));
        Assert.Single(_provider.Created);
        Assert.Equal(AlertTicketDeliveryState.Completed, Assert.Single(await AlertsAsync()).TicketDelivery!.State);
    }

    [Fact]
    public async Task ConcurrentCopiesOfAnAlertCreateOnlyOneTicket()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 1, cooldown: 0);
        await Service().CheckPinnedDomainsAsync();
        await Service().CheckPinnedDomainsAsync();
        var alerts = await AlertsAsync();
        Assert.Equal(2, alerts.Count);
        _provider.CreateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.AllowCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new FakeDbContextFactory(_connectionString);
        var first = ScheduledTicketDelivery.DeliverOneAsync(factory, TicketService(), NullLogger.Instance, alerts[1].Id, CancellationToken.None);
        try
        {
            await _provider.CreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = ScheduledTicketDelivery.DeliverOneAsync(factory, TicketService(), NullLogger.Instance, alerts[0].Id, CancellationToken.None);
            _provider.AllowCreate.SetResult();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            _provider.AllowCreate.TrySetResult();
        }
        Assert.Single(_provider.Created);
        await using var verify = CreateContext();
        Assert.Single(await verify.AlertTickets.ToListAsync());
    }

    [Fact]
    public async Task ResolutionDuringDeliveryWaitsAndClosesTheNewTicket()
    {
        await ConfigureAsync(AlertTicketTrigger.Delay, delay: 1);
        await Service().CheckPinnedDomainsAsync();
        var id = Assert.Single(await AlertsAsync()).Id;
        _provider.CreateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _provider.AllowCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = ScheduledTicketDelivery.DeliverOneAsync(new FakeDbContextFactory(_connectionString), TicketService(), NullLogger.Instance, id, CancellationToken.None);
        try
        {
            await _provider.CreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var resolution = Service().ResolveDomainAlertAsync("delay.example");
            _provider.AllowCreate.SetResult();
            await Task.WhenAll(delivery, resolution).WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            _provider.AllowCreate.TrySetResult();
        }
        Assert.True(Assert.Single(await AlertsAsync()).IsResolved);
        Assert.Single(_provider.Created);
        Assert.Single(_provider.Closed);
        await using var verify = CreateContext();
        Assert.False((await verify.AlertTickets.SingleAsync()).IsOpen);
    }
}
