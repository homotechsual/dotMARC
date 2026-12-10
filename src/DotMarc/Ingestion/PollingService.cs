using DotMarc.Data;
using DotMarc.Baselines;
using DotMarc.Dns;
using DotMarc.DnsPush;
using DotMarc.Graph;
using DotMarc.IpEnrichment;
using DotMarc.MtaSts;
using DotMarc.Notifications;
using DotMarc.Reporting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace DotMarc.Ingestion;

public sealed class PollingService : BackgroundService
{
    /// <summary>Arbitrary fixed key for this service's Postgres advisory lock. Multiple replicas
    /// may run this service concurrently; only the one that acquires this transaction-scoped lock
    /// for a given cycle actually polls the mailbox - others skip that cycle and try again next
    /// interval. Prevents duplicate Graph calls and duplicate-report races when scaled beyond one
    /// replica.</summary>
    internal const long PollingLeaderLockKey = 84_200_001;

    /// <summary>Arbitrary fixed key for this service's DMARC-check advisory lock - distinct from
    /// PollingLeaderLockKey so the mailbox-poll cycle and the DMARC DNS-check cycle run under
    /// independent locks rather than being forced to share the same leader/timing.</summary>
    internal const long DmarcCheckLeaderLockKey = 84_200_003;

    /// <summary>Arbitrary fixed key for this service's MTA-STS-check advisory lock - distinct
    /// from the other two so this cycle runs under its own independent lock/timing.</summary>
    internal const long MtaStsCheckLeaderLockKey = 84_200_005;

    internal const long TlsrptCheckLeaderLockKey = 84_200_007;

    internal const long TlsrptPollingLeaderLockKey = 84_200_009;

    /// <summary>Arbitrary fixed key for this service's DMARC-authorization-check advisory lock - 
    /// independent of DmarcCheckLeaderLockKey since the own-record check and the authorization
    /// check are now two fully independent checks with their own staleness tracking.</summary>
    internal const long DmarcAuthorizationCheckLeaderLockKey = 84_200_011;

    internal const long SpfCheckLeaderLockKey = 84_200_013;

    internal const long MxCheckLeaderLockKey = 84_200_015;

    /// <summary>Arbitrary fixed key for this service's DKIM-check advisory lock. Runs on the same
    /// schedule as every other check even though most domains will have no selectors configured
    /// yet (RunSingleDkimCheckAsync short-circuits to NotConfigured in that case) - simpler than
    /// trying to filter the staleness query by DkimSelectors.Count, which doesn't translate cleanly
    /// through the List&lt;string&gt; value converter.</summary>
    internal const long DkimCheckLeaderLockKey = 84_200_017;

    internal const long DnsProviderCheckLeaderLockKey = 84_200_019;

    internal const long IpEnrichmentLeaderLockKey = 84_200_021;

    internal const long AuthDetailBackfillLeaderLockKey = 84_200_023;

    private sealed record PollCycleCounts(int MessagesChecked, int ReportsParsed, int ParseFailures);

    private readonly IGraphMailboxClient? _graphClient;
    private readonly DotMarcDbContext? _context;
    private readonly IAlertingService? _alertingService;
    private readonly ILogger<PollingService> _logger;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly PollNowSignal? _pollNow;
    private readonly GraphOptions? _options;

    /// <summary>Constructor used by tests: operates directly against an already-open
    /// IGraphMailboxClient and DotMarcDbContext, bypassing DI scoping entirely.</summary>
    public PollingService(IGraphMailboxClient graphClient, DotMarcDbContext context, ILogger<PollingService> logger)
        : this(graphClient, context, null, logger)
    {
    }

    public PollingService(IGraphMailboxClient graphClient, DotMarcDbContext context, IAlertingService? alertingService, ILogger<PollingService> logger)
    {
        _graphClient = graphClient;
        _context = context;
        _alertingService = alertingService;
        _logger = logger;
    }

    /// <summary>Constructor used by the host: creates a fresh DI scope per poll, since
    /// DotMarcDbContext is registered scoped and this service itself is a singleton.
    /// <see cref="ActivatorUtilitiesConstructorAttribute"/> disambiguates constructor selection
    /// for the DI container: both IGraphMailboxClient and DotMarcDbContext are also registered
    /// in DI (Tasks 5 and 2 respectively), so without this attribute the other constructor's
    /// parameters would all be resolvable too, and the container would throw on activation
    /// rather than pick one.</summary>
    [ActivatorUtilitiesConstructor]
    public PollingService(IServiceScopeFactory scopeFactory, IOptions<GraphOptions> options, IAlertingService alertingService, PollNowSignal pollNow, ILogger<PollingService> logger)
    {
        _scopeFactory = scopeFactory;
        _pollNow = pollNow;
        _options = options.Value;
        _alertingService = alertingService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromSeconds(_options?.PollIntervalSeconds ?? 300);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_scopeFactory is not null)
                {
                    using var scope = _scopeFactory.CreateScope();
                    var context = scope.ServiceProvider.GetRequiredService<DotMarcDbContext>();

                    // Requests made before this poll are answered by it, whether it works or not.
                    var pollNowRequests = _pollNow?.TakeRequests() ?? [];
                    try
                    {
                        var graphClient = scope.ServiceProvider.GetRequiredService<IGraphMailboxClient>();
                        await RunPollCycleAsync(graphClient, context, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Mailbox poll cycle failed; will retry next interval.");
                    }
                    finally
                    {
                        PollNowSignal.Complete(pollNowRequests);
                    }

                    try
                    {
                        // The two cycles share this one scoped DotMarcDbContext. If the poll cycle
                        // above failed, it may have left half-built entities tracked as Added/Modified
                        // on this context; without clearing the tracker first, the DMARC cycle's own
                        // SaveChangesAsync could flush those leftovers alongside its own changes.
                        context.ChangeTracker.Clear();
                        var dmarcChecker = scope.ServiceProvider.GetRequiredService<IDmarcDnsChecker>();
                        await RunDmarcCheckCycleAsync(context, dmarcChecker, _options!.MailboxAddress, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "DMARC check cycle failed; will retry next interval.");
                    }

                    try
                    {
                        context.ChangeTracker.Clear();
                        var dmarcChecker = scope.ServiceProvider.GetRequiredService<IDmarcDnsChecker>();
                        await RunDmarcAuthorizationCheckCycleAsync(context, dmarcChecker, _options!.MailboxAddress, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "DMARC authorization check cycle failed; will retry next interval.");
                    }

                    try
                    {
                        context.ChangeTracker.Clear();
                        var spfChecker = scope.ServiceProvider.GetRequiredService<ISpfDnsChecker>();
                        await RunSpfCheckCycleAsync(context, spfChecker, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "SPF check cycle failed; will retry next interval.");
                    }

                    try
                    {
                        context.ChangeTracker.Clear();
                        var mxChecker = scope.ServiceProvider.GetRequiredService<IMxDnsChecker>();
                        await RunMxCheckCycleAsync(context, mxChecker, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "MX check cycle failed; will retry next interval.");
                    }

                    try
                    {
                        context.ChangeTracker.Clear();
                        var dkimChecker = scope.ServiceProvider.GetRequiredService<IDkimDnsChecker>();
                        await RunDkimCheckCycleAsync(context, dkimChecker, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "DKIM check cycle failed; will retry next interval.");
                    }

                    try
                    {
                        context.ChangeTracker.Clear();
                        var dnsProviderDetector = scope.ServiceProvider.GetRequiredService<IDnsProviderDetector>();
                        await RunDnsProviderCheckCycleAsync(context, dnsProviderDetector, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "DNS provider check cycle failed; will retry next interval.");
                    }

                    try
                    {
                        context.ChangeTracker.Clear();
                        var ipLookup = scope.ServiceProvider.GetRequiredService<IIpInfoLookup>();
                        var ipDbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<DotMarcDbContext>>();
                        await RunIpEnrichmentCycleAsync(context, ipLookup, ipDbFactory, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "IP enrichment cycle failed; will retry next interval.");
                    }

                    try
                    {
                        context.ChangeTracker.Clear();
                        await RunAuthDetailBackfillCycleAsync(context, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Auth-detail backfill cycle failed; will retry next interval.");
                    }

                    if (!string.IsNullOrWhiteSpace(_options!.TlsrptMailboxAddress))
                    {
                        try
                        {
                            context.ChangeTracker.Clear();
                            var tlsrptGraphClient = scope.ServiceProvider.GetRequiredService<ITlsrptGraphMailboxClient>();
                            await RunTlsrptPollCycleAsync(tlsrptGraphClient, context, _options.TlsrptMailboxAddress, stoppingToken).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "TLSRPT mailbox poll cycle failed; will retry next interval.");
                        }

                        try
                        {
                            context.ChangeTracker.Clear();
                            var tlsrptChecker = scope.ServiceProvider.GetRequiredService<ITlsrptDnsChecker>();
                            await RunTlsrptCheckCycleAsync(context, tlsrptChecker, _options.TlsrptMailboxAddress, stoppingToken).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "TLSRPT check cycle failed; will retry next interval.");
                        }
                    }

                    try
                    {
                        context.ChangeTracker.Clear();
                        var mtaStsOptions = scope.ServiceProvider.GetRequiredService<IOptions<MtaStsOptions>>().Value;
                        var dnsVerifier = scope.ServiceProvider.GetRequiredService<IMtaStsDnsVerifier>();
                        var servingVerifier = scope.ServiceProvider.GetRequiredService<IMtaStsServingVerifier>();
                        var hostProvisioner = scope.ServiceProvider.GetRequiredService<IMtaStsHostProvisioner>();
                        await RunMtaStsCheckCycleAsync(context, dnsVerifier, servingVerifier, hostProvisioner, mtaStsOptions.HostingHostname, stoppingToken).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "MTA-STS check cycle failed; will retry next interval.");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Poll cycle failed; will retry next interval.");
            }

            if (_pollNow is null)
            {
                await Task.Delay(interval, stoppingToken).ConfigureAwait(false);
            }
            else
            {
                await _pollNow.WaitAsync(interval, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Runs a single poll cycle against the constructor-supplied client/context (test
    /// entry point).</summary>
    public Task PollOnceAsync(CancellationToken cancellationToken) =>
        PollOnceAsync(_graphClient!, _context!, cancellationToken);

    /// <summary>Wraps <see cref="PollOnceAsync(IGraphMailboxClient, DotMarcDbContext,
    /// CancellationToken)"/> in the leader-election lock: tries to acquire
    /// <see cref="PollingLeaderLockKey"/> as a transaction-scoped advisory lock on a dedicated
    /// connection, skips the cycle entirely if another replica already holds it, and otherwise
    /// polls and then releases the lock by committing that transaction. The lock is
    /// transaction-scoped rather than session-scoped specifically so it can never outlive a
    /// pooled connection being returned to the pool without an explicit unlock.</summary>
    internal async Task RunPollCycleAsync(IGraphMailboxClient graphClient, DotMarcDbContext context, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", PollingLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the polling lock for this cycle; skipping.");
            return;
        }

        try
        {
            PollCycleCounts counts;
            try
            {
                counts = await PollOnceAsync(graphClient, context, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                context.ChangeTracker.Clear();
                try
                {
                    await RecordPollCycleAsync(context, new PollCycleCounts(0, 0, 0), succeeded: false, ex.Message, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception recordEx)
                {
                    _logger.LogWarning(recordEx, "Could not record the failed poll cycle; the original failure follows.");
                }
                throw;
            }

            await RecordPollCycleAsync(context, counts, succeeded: true, errorMessage: null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs a DMARC DNS status check for every domain whose last check (DmarcCheckedUtc)
    /// is null or more than 24 hours old - independent of, and under a separate advisory lock from,
    /// the mailbox poll cycle above, since the two concerns don't need to share timing or a leader.
    /// A failed lookup retains its last successful observation and is retried next cycle.</summary>
    internal async Task RunDmarcCheckCycleAsync(DotMarcDbContext context, IDmarcDnsChecker dmarcChecker, string mailboxAddress, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", DmarcCheckLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the DMARC-check lock for this cycle; skipping.");
            return;
        }

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            var nowUtc = DateTimeOffset.UtcNow;
            var staleDomains = await context.Domains
                .Where(d => d.DmarcCheckedUtc == null || d.DmarcCheckedUtc < cutoff
                    || d.DmarcCheckFailedUtc > d.DmarcCheckedUtc
                    || d.AlertStates.Any(state => (state.Item == DnsHealthItems.Dmarc || state.Item == DnsHealthItems.DmarcPolicy || state.Item == DnsHealthItems.DmarcTarget) && state.RecheckDueUtc <= nowUtc && d.DmarcCheckedUtc < state.RecheckDueUtc))
                .WithBaselineExpectations().AsSplitQuery()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var anyUpdated = false;
            foreach (var domain in staleDomains)
            {
                try
                {
                    await RunSingleDmarcCheckAsync(domain, dmarcChecker, mailboxAddress, cancellationToken).ConfigureAwait(false);
                    anyUpdated = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "DMARC DNS check failed for {Domain}; will retry next cycle.", domain.Name);
                    if (domain.DmarcCheckFailedUtc is not null) anyUpdated = true;
                }
            }

            if (anyUpdated)
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task RunTlsrptCheckCycleAsync(DotMarcDbContext context, ITlsrptDnsChecker tlsrptChecker, string mailboxAddress, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", TlsrptCheckLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the TLSRPT-check lock for this cycle; skipping.");
            return;
        }

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            var nowUtc = DateTimeOffset.UtcNow;
            var staleDomains = await context.Domains
                .Where(domain => domain.TlsrptCheckedUtc == null || domain.TlsrptCheckedUtc < cutoff
                    || domain.TlsrptCheckFailedUtc > domain.TlsrptCheckedUtc
                    || domain.AlertStates.Any(state => state.Item == DnsHealthItems.Tlsrpt && state.RecheckDueUtc <= nowUtc && domain.TlsrptCheckedUtc < state.RecheckDueUtc))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var anyUpdated = false;
            foreach (var domain in staleDomains)
            {
                try
                {
                    await RunSingleTlsrptCheckAsync(domain, tlsrptChecker, mailboxAddress, cancellationToken).ConfigureAwait(false);
                    anyUpdated = true;
                }
                catch (Exception ex)
                {
                    anyUpdated = true;
                    _logger.LogWarning(ex, "TLSRPT DNS check failed for {Domain}; will retry next cycle.", domain.Name);
                }
            }

            if (anyUpdated)
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One domain's DMARC DNS check - factored out of RunDmarcCheckCycleAsync's loop so
    /// a manual "recheck now" action (DomainDetail.razor) can run the exact same check outside the
    /// scheduled batch cycle, without duplicating the result-to-field mapping. Does not save; the
    /// caller decides transaction/persistence scope (the batch cycle saves once for the whole
    /// batch, a manual recheck saves immediately for just the one domain).</summary>
    internal static async Task RunSingleDmarcCheckAsync(Domain domain, IDmarcDnsChecker dmarcChecker, string mailboxAddress, CancellationToken cancellationToken)
    {
        DmarcCheckResult result;
        try
        {
            result = await dmarcChecker.CheckAsync(domain.Name, mailboxAddress, cancellationToken, DomainBaselineResolver.OperationalReportingDestination(domain)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
        {
            domain.DmarcCheckFailedUtc = DateTimeOffset.UtcNow;
            throw;
        }
        domain.DmarcCheckStatus = result.Status;
        domain.DmarcCheckedUtc = DateTimeOffset.UtcNow;
        domain.DmarcCheckFailedUtc = null;
        domain.DmarcCheckDetail = result.Detail;
        domain.DmarcPolicy = result.Policy?.Policy;
        domain.DmarcSubdomainPolicy = result.Policy?.SubdomainPolicy;
        domain.DmarcPercent = result.Policy?.Percent;
        domain.DmarcNonExistentSubdomainPolicy = result.Analysis?.NonExistentPolicy;
        domain.DmarcTesting = result.Analysis?.Testing ?? false;
        domain.DmarcRecords = result.Analysis is { } analysis ? [.. analysis.Records, .. analysis.IgnoredCandidates] : [];
        domain.DmarcProblems = result.Analysis?.Problems.Select(problem => problem.Stored).ToList() ?? [];
    }

    /// <summary>TLSRPT counterpart to RunSingleDmarcCheckAsync - see its remarks.</summary>
    internal static async Task RunSingleTlsrptCheckAsync(Domain domain, ITlsrptDnsChecker tlsrptChecker, string mailboxAddress, CancellationToken cancellationToken)
    {
        TlsrptCheckResult result;
        try
        {
            result = await tlsrptChecker.CheckAsync(domain.Name, mailboxAddress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            domain.TlsrptCheckFailedUtc = DateTimeOffset.UtcNow;
            throw;
        }
        domain.TlsrptCheckStatus = result.Status;
        domain.TlsrptCheckedUtc = DateTimeOffset.UtcNow;
        domain.TlsrptCheckFailedUtc = null;
        domain.TlsrptCheckDetail = result.Detail;
    }

    /// <summary>DMARC-authorization counterpart to RunSingleDmarcCheckAsync - see its remarks.
    /// Independent of sending intent; configured report destinations still require authorization.</summary>
    internal static async Task RunSingleDmarcAuthorizationCheckAsync(Domain domain, IDmarcDnsChecker dmarcChecker, string mailboxAddress, CancellationToken cancellationToken)
    {
        var addresses = domain.DmarcRecords.SelectMany(DotMarc.Dns.DmarcRua.Parse)
            .Where(entry => entry.HasMailtoScheme && entry.Address.Contains('@')).Select(entry => entry.Address)
            .Concat(DomainBaselineResolver.OperationalReportingDestination(domain) ? [mailboxAddress] : Array.Empty<string>())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (addresses.Count == 0)
        {
            domain.DmarcAuthorizationCheckStatus = DmarcAuthorizationCheckStatus.NotApplicable;
            domain.DmarcAuthorizationCheckedUtc = DateTimeOffset.UtcNow;
            domain.DmarcAuthorizationCheckFailedUtc = null;
            domain.DmarcAuthorizationCheckDetail = "Reporting is optional and the last observed DMARC record has no reporting mailboxes.";
            return;
        }
        var results = new List<DmarcAuthorizationCheckResult>();
        try
        {
            foreach (var address in addresses)
                results.Add(await dmarcChecker.CheckAuthorizationAsync(domain.Name, address, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception)
        {
            domain.DmarcAuthorizationCheckFailedUtc = DateTimeOffset.UtcNow;
            throw;
        }
        domain.DmarcAuthorizationCheckStatus = results.Any(result => result.Status == DmarcAuthorizationCheckStatus.Missing)
            ? DmarcAuthorizationCheckStatus.Missing
            : results.Any(result => result.Status == DmarcAuthorizationCheckStatus.Ok)
                ? DmarcAuthorizationCheckStatus.Ok : DmarcAuthorizationCheckStatus.NotApplicable;
        domain.DmarcAuthorizationCheckedUtc = DateTimeOffset.UtcNow;
        domain.DmarcAuthorizationCheckFailedUtc = null;
        var details = results.Where(result => result.Detail is not null).Select(result => result.Detail);
        domain.DmarcAuthorizationCheckDetail = string.Join(" ", details) is { Length: > 0 } detail ? detail : null;
    }

    /// <summary>SPF counterpart to RunSingleDmarcCheckAsync - see its remarks.</summary>
    internal static async Task RunSingleSpfCheckAsync(Domain domain, ISpfDnsChecker spfChecker, CancellationToken cancellationToken)
    {
        SpfCheckResult result;
        try
        {
            result = await spfChecker.CheckAsync(domain.Name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
        {
            domain.SpfCheckFailedUtc = DateTimeOffset.UtcNow;
            throw;
        }
        domain.SpfCheckStatus = result.Status;
        domain.SpfCheckedUtc = DateTimeOffset.UtcNow;
        domain.SpfCheckFailedUtc = null;
        domain.SpfCheckDetail = result.Detail;
        if (result.Ranges is { } ranges)
        {
            domain.SpfRangesJson = SpfServiceRanges.Serialize(ranges);
        }
    }

    /// <summary>MX counterpart to RunSingleDmarcCheckAsync - see its remarks.</summary>
    internal static async Task RunSingleMxCheckAsync(Domain domain, IMxDnsChecker mxChecker, CancellationToken cancellationToken)
    {
        MxCheckResult result;
        try
        {
            result = await mxChecker.CheckAsync(domain.Name, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or OperationCanceledException)
        {
            domain.MxCheckFailedUtc = DateTimeOffset.UtcNow;
            throw;
        }
        domain.MxCheckStatus = result.Status;
        domain.MxCheckedUtc = DateTimeOffset.UtcNow;
        domain.MxCheckFailedUtc = null;
        domain.MxCheckDetail = result.Detail;
    }

    /// <summary>DKIM is opt-in: with no selectors configured, this short-circuits to NotConfigured
    /// (a neutral default, not a failure) without calling the checker at all.</summary>
    internal static async Task RunSingleDkimCheckAsync(Domain domain, IDkimDnsChecker dkimChecker, CancellationToken cancellationToken)
    {
        var selectors = DkimSelectorResolver.Resolve(domain);
        if (selectors.Count == 0)
        {
            domain.DkimCheckStatus = DkimCheckStatus.NotConfigured;
            domain.DkimCheckedUtc = DateTimeOffset.UtcNow;
            domain.DkimCheckFailedUtc = null;
            domain.DkimCheckDetail = null;
            return;
        }

        var expectedRecords = domain.DkimRecords.Select(record => new DkimExpectedRecord(record.Selector, record.RecordType, record.Value)).ToList();
        DkimCheckResult result;
        try
        {
            result = await dkimChecker.CheckAsync(domain.Name, selectors, cancellationToken, expectedRecords, DomainBaselineResolver.OperationalSending(domain)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            domain.DkimCheckFailedUtc = DateTimeOffset.UtcNow;
            throw;
        }
        domain.DkimCheckStatus = result.Status;
        domain.DkimCheckedUtc = DateTimeOffset.UtcNow;
        domain.DkimCheckFailedUtc = null;
        domain.DkimCheckDetail = result.Detail;
    }

    /// <summary>DNS provider counterpart to RunSingleSpfCheckAsync - see its remarks. Unlike the
    /// other single-domain check methods, this one also writes a resolved zone name
    /// (Domain.DnsZone) alongside the status - see DnsProviderDetector's doc comment for what that
    /// means when the domain isn't itself the zone apex.</summary>
    internal static async Task RunSingleDnsProviderCheckAsync(Domain domain, IDnsProviderDetector dnsProviderDetector, CancellationToken cancellationToken)
    {
        var result = await dnsProviderDetector.DetectAsync(domain.Name, cancellationToken).ConfigureAwait(false);
        domain.DnsProvider = result.Provider;
        domain.DnsZone = result.ZoneName;
        domain.DnsProviderCheckedUtc = DateTimeOffset.UtcNow;
        domain.DnsNameservers = result.Nameservers.ToList();
    }

    /// <summary>Runs a DNS provider/zone check for every domain whose last check
    /// (DnsProviderCheckedUtc) is null or more than 24 hours old.</summary>
    internal async Task RunDnsProviderCheckCycleAsync(DotMarcDbContext context, IDnsProviderDetector dnsProviderDetector, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", DnsProviderCheckLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the DNS-provider-check lock for this cycle; skipping.");
            return;
        }

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            var nowUtc = DateTimeOffset.UtcNow;
            var staleDomains = await context.Domains
                .Where(d => d.DnsProviderCheckedUtc == null || d.DnsProviderCheckedUtc < cutoff
                    || d.AlertStates.Any(state => state.Item == DnsHealthItems.Nameservers && state.RecheckDueUtc <= nowUtc && d.DnsProviderCheckedUtc < state.RecheckDueUtc))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var anyUpdated = false;
            foreach (var domain in staleDomains)
            {
                try
                {
                    await RunSingleDnsProviderCheckAsync(domain, dnsProviderDetector, cancellationToken).ConfigureAwait(false);
                    anyUpdated = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "DNS provider check failed for {Domain}; will retry next cycle.", domain.Name);
                }
            }

            if (anyUpdated)
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private const int IpEnrichmentBatchSize = 25;

    /// <summary>Enriches source IPs proactively instead of waiting for a domain's Sources tab to
    /// be viewed (the only trigger before this cycle existed). Bounded per cycle so a large
    /// backlog after a bulk import doesn't turn one poll interval into a long RDAP hammering
    /// session - the remainder is simply picked up on the next cycle.</summary>
    internal async Task RunIpEnrichmentCycleAsync(DotMarcDbContext context, IIpInfoLookup ipLookup, IDbContextFactory<DotMarcDbContext> dbFactory, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", IpEnrichmentLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the IP-enrichment lock for this cycle; skipping.");
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var candidateIps = await context.ReportRecords
            .Select(r => r.SourceIp)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var cachedInfo = await IpInfoService.GetCachedAsync(context, candidateIps, cancellationToken).ConfigureAwait(false);

        var toEnrich = candidateIps
            .Where(ip => IpInfoService.NeedsLookup(cachedInfo.GetValueOrDefault(ip), nowUtc))
            .Take(IpEnrichmentBatchSize)
            .ToList();

        foreach (var ip in toEnrich)
        {
            try
            {
                await IpInfoService.EnrichAsync(dbFactory, ipLookup, ip, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "IP enrichment failed for {SourceIp}; will retry next cycle.", ip);
            }
        }
    }

    private const int AuthDetailBackfillBatchSize = 25;

    /// <summary>One-time-per-report catch-up for reports ingested before this feature shipped:
    /// re-parses each report's stored RawXml and populates the AuthDetail/OverrideReason child
    /// rows its ReportRecords never got. Matches candidate reports by
    /// AuthDetailBackfilledUtc IS NULL (set unconditionally once a report is processed here,
    /// success or skip - not by "has any child rows", since a report with genuinely no
    /// auth_results detail would otherwise look perpetually unbackfilled and be retried forever).
    /// Bounded per cycle and resumable, same shape as RunIpEnrichmentCycleAsync.</summary>
    internal async Task RunAuthDetailBackfillCycleAsync(DotMarcDbContext context, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", AuthDetailBackfillLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the auth-detail-backfill lock for this cycle; skipping.");
            return;
        }

        // Include(Raw): the backfill re-parses each report's stored XML, which ordinary report
        // queries deliberately don't load.
        var candidateReports = await context.Reports
            .Include(r => r.Raw)
            .Include(r => r.Records)
            .Where(r => r.AuthDetailBackfilledUtc == null)
            .OrderBy(r => r.Id)
            .Take(AuthDetailBackfillBatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var report in candidateReports)
        {
            try
            {
                var parsed = DmarcReportParser.Parse(System.Text.Encoding.UTF8.GetBytes(report.RawXml));

                // Both lists were derived from the same feedback.Record array in the same order
                // (see DmarcReportParser.Parse and StoreReportAsync's foreach) - Id ascending is a
                // safe, unambiguous ordinal proxy for "the order these were originally inserted in".
                var orderedRecords = report.Records.OrderBy(r => r.Id).ToList();

                if (orderedRecords.Count == parsed.Records.Count)
                {
                    for (var i = 0; i < orderedRecords.Count; i++)
                    {
                        var storedRecord = orderedRecords[i];
                        var parsedRecord = parsed.Records[i];

                        foreach (var detail in parsedRecord.AuthDetails)
                        {
                            storedRecord.AuthDetails.Add(new ReportRecordAuthDetail
                            {
                                Mechanism = detail.Mechanism,
                                Domain = detail.Domain,
                                Result = detail.Result,
                                Selector = detail.Selector,
                                Scope = detail.Scope,
                                HumanResult = detail.HumanResult
                            });
                        }

                        foreach (var reason in parsedRecord.OverrideReasons)
                        {
                            storedRecord.OverrideReasons.Add(new ReportRecordPolicyOverrideReason
                            {
                                Type = reason.Type,
                                Comment = reason.Comment
                            });
                        }
                    }
                }
                else
                {
                    _logger.LogWarning(
                        "Report {ReportId} has {StoredCount} stored records but re-parsing RawXml produced {ParsedCount}; leaving it without auth detail.",
                        report.Id, orderedRecords.Count, parsed.Records.Count);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to backfill auth detail for report {ReportId}; RawXml may no longer be parseable.", report.Id);
            }

            // Marked handled either way - a permanently-unparseable RawXml or a genuine
            // record-count mismatch must not be retried forever on every future cycle.
            report.AuthDetailBackfilledUtc = DateTimeOffset.UtcNow;
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Runs a DMARC authorization-record check for every domain whose last check
    /// (DmarcAuthorizationCheckedUtc) is null or more than 24 hours old.</summary>
    internal async Task RunDmarcAuthorizationCheckCycleAsync(DotMarcDbContext context, IDmarcDnsChecker dmarcChecker, string mailboxAddress, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", DmarcAuthorizationCheckLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the DMARC-authorization-check lock for this cycle; skipping.");
            return;
        }

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            var nowUtc = DateTimeOffset.UtcNow;
            var staleDomains = await context.Domains
                .Where(d => d.DmarcAuthorizationCheckedUtc == null || d.DmarcAuthorizationCheckedUtc < cutoff
                    || d.DmarcAuthorizationCheckFailedUtc > d.DmarcAuthorizationCheckedUtc
                    || d.DmarcCheckedUtc > d.DmarcAuthorizationCheckedUtc
                    || d.AlertStates.Any(state => state.Item == DnsHealthItems.DmarcAuthorization && state.RecheckDueUtc <= nowUtc && d.DmarcAuthorizationCheckedUtc < state.RecheckDueUtc))
                .WithBaselineExpectations().AsSplitQuery()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var anyUpdated = false;
            foreach (var domain in staleDomains)
            {
                try
                {
                    await RunSingleDmarcAuthorizationCheckAsync(domain, dmarcChecker, mailboxAddress, cancellationToken).ConfigureAwait(false);
                    anyUpdated = true;
                }
                catch (Exception ex)
                {
                    anyUpdated = true;
                    _logger.LogWarning(ex, "DMARC authorization check failed for {Domain}; will retry next cycle.", domain.Name);
                }
            }

            if (anyUpdated)
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs an SPF check for every domain whose last check (SpfCheckedUtc) is null or more
    /// than 24 hours old.</summary>
    internal async Task RunSpfCheckCycleAsync(DotMarcDbContext context, ISpfDnsChecker spfChecker, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", SpfCheckLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the SPF-check lock for this cycle; skipping.");
            return;
        }

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            var nowUtc = DateTimeOffset.UtcNow;
            var staleDomains = await context.Domains
                // Also a domain whose DNS health alert is waiting for its confirmation recheck (see
                // DnsHealthAlertEvaluator): re-running the check now is what confirms or clears the failure.
                .Where(d => d.SpfCheckedUtc == null || d.SpfCheckedUtc < cutoff
                    || d.SpfCheckFailedUtc > d.SpfCheckedUtc
                    || d.AlertStates.Any(state => state.Item == DnsHealthItems.Spf && state.RecheckDueUtc <= nowUtc && d.SpfCheckedUtc < state.RecheckDueUtc))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var anyUpdated = false;
            foreach (var domain in staleDomains)
            {
                try
                {
                    await RunSingleSpfCheckAsync(domain, spfChecker, cancellationToken).ConfigureAwait(false);
                    anyUpdated = true;
                    await ReturnPathSpfMonitor.RefreshAsync(context, domain, spfChecker, _logger, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "SPF check failed for {Domain}; will retry next cycle.", domain.Name);
                    if (domain.SpfCheckFailedUtc is not null) anyUpdated = true;
                }
            }

            if (anyUpdated)
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs an MX check for every domain whose last check (MxCheckedUtc) is null or more
    /// than 24 hours old.</summary>
    internal async Task RunMxCheckCycleAsync(DotMarcDbContext context, IMxDnsChecker mxChecker, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", MxCheckLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the MX-check lock for this cycle; skipping.");
            return;
        }

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            var nowUtc = DateTimeOffset.UtcNow;
            var staleDomains = await context.Domains
                .Where(d => d.MxCheckedUtc == null || d.MxCheckedUtc < cutoff
                    || d.MxCheckFailedUtc > d.MxCheckedUtc
                    || d.AlertStates.Any(state => state.Item == DnsHealthItems.Mx && state.RecheckDueUtc <= nowUtc && d.MxCheckedUtc < state.RecheckDueUtc))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var anyUpdated = false;
            foreach (var domain in staleDomains)
            {
                try
                {
                    await RunSingleMxCheckAsync(domain, mxChecker, cancellationToken).ConfigureAwait(false);
                    anyUpdated = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "MX check failed for {Domain}; will retry next cycle.", domain.Name);
                    if (domain.MxCheckFailedUtc is not null) anyUpdated = true;
                }
            }

            if (anyUpdated)
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs a DKIM check for every domain whose last check (DkimCheckedUtc) is null or
    /// more than 24 hours old. Most domains have no selectors configured, so most iterations of
    /// this loop are the cheap NotConfigured short-circuit inside RunSingleDkimCheckAsync, not an
    /// actual DNS call.</summary>
    internal async Task RunDkimCheckCycleAsync(DotMarcDbContext context, IDkimDnsChecker dkimChecker, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", DkimCheckLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the DKIM-check lock for this cycle; skipping.");
            return;
        }

        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            var nowUtc = DateTimeOffset.UtcNow;
            var staleDomains = await context.Domains
                .Include(d => d.DkimRecords)
                .Where(d => d.DkimCheckedUtc == null || d.DkimCheckedUtc < cutoff
                    || d.DkimCheckFailedUtc > d.DkimCheckedUtc
                    || d.AlertStates.Any(state => state.Item == DnsHealthItems.Dkim && state.RecheckDueUtc <= nowUtc && d.DkimCheckedUtc < state.RecheckDueUtc))
                .WithBaselineExpectations().AsSplitQuery()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var anyUpdated = false;
            foreach (var domain in staleDomains)
            {
                try
                {
                    await RunSingleDkimCheckAsync(domain, dkimChecker, cancellationToken).ConfigureAwait(false);
                    anyUpdated = true;
                }
                catch (Exception ex)
                {
                    anyUpdated = true;
                    _logger.LogWarning(ex, "DKIM check failed for {Domain}; will retry next cycle.", domain.Name);
                }
            }

            if (anyUpdated)
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal async Task RunTlsrptPollCycleAsync(IGraphMailboxClient graphClient, DotMarcDbContext context, string mailboxAddress, CancellationToken cancellationToken)
    {
        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");
        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction);
        lockCommand.Parameters.AddWithValue("key", TlsrptPollingLeaderLockKey);
        if (!(bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
        {
            _logger.LogDebug("Another instance already holds the TLSRPT polling lock for this cycle; skipping.");
            return;
        }

        try
        {
            foreach (var message in await graphClient.GetUnreadMessagesAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!message.HasAttachments)
                {
                    continue;
                }

                var messageKey = $"tlsrpt:{mailboxAddress}:{message.Id}";
                if (await context.ProcessedMessages.AnyAsync(processed => processed.GraphMessageId == messageKey, cancellationToken).ConfigureAwait(false))
                {
                    await graphClient.MarkAsReadAsync(message.Id, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    var attachments = await graphClient.GetAttachmentsAsync(message.Id, cancellationToken).ConfigureAwait(false);
                    ParsedTlsrptReport? parsed = null;
                    Exception? lastError = null;
                    foreach (var attachment in attachments)
                    {
                        try
                        {
                            parsed = TlsrptReportParser.Parse(ReportDecompressor.Decompress(attachment.ContentBytes));
                            break;
                        }
                        catch (Exception exception)
                        {
                            lastError = exception;
                        }
                    }

                    if (parsed is null)
                    {
                        throw new InvalidDataException("Message has no TLSRPT report attachment.", lastError);
                    }

                    await StoreTlsrptReportAsync(context, parsed, cancellationToken).ConfigureAwait(false);
                    await RecordProcessedMessageAsync(context, messageKey, cancellationToken).ConfigureAwait(false);

                    if (_alertingService is not null)
                    {
                        await _alertingService.HandleTlsrptReportAsync(
                            parsed.Domain,
                            parsed.Policies.Sum(policy => policy.FailedSessionCount),
                            parsed.Policies.SelectMany(policy => policy.FailureDetails).Select(detail => detail.ResultType).ToList(),
                            cancellationToken).ConfigureAwait(false);
                    }

                    await graphClient.MarkAsReadAsync(message.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    context.ChangeTracker.Clear();
                    await RecordParseFailureAsync(context, messageKey, exception.Message, cancellationToken).ConfigureAwait(false);
                    _logger.LogWarning(exception, "Failed to parse TLSRPT message {MessageId}; leaving unread for retry.", message.Id);
                }
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Runs MTA-STS DNS verification/provisioning checks for every enabled domain that's
    /// due - a shorter ~15 minute window for anything not yet Active (a customer onboarding is
    /// actively watching progress), a 24 hour window for already-Active domains (catches
    /// certificate renewal failures or an accidentally-removed CNAME, same cadence as the DMARC
    /// cycle). No-ops entirely, without acquiring the lock, if this deployment has no
    /// MtaSts:HostingHostname configured - MTA-STS hosting is opt-in per deployment, not just per
    /// domain.</summary>
    internal async Task RunMtaStsCheckCycleAsync(
        DotMarcDbContext context,
        IMtaStsDnsVerifier dnsVerifier,
        IMtaStsServingVerifier servingVerifier,
        IMtaStsHostProvisioner hostProvisioner,
        string? hostingHostname,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(hostingHostname))
        {
            return;
        }

        var connectionString = context.Database.GetConnectionString()
            ?? throw new InvalidOperationException("DotMarcDbContext has no connection string configured.");

        await using var lockConnection = new NpgsqlConnection(connectionString);
        await lockConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var lockTransaction = await lockConnection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        bool acquired;
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)", lockConnection, lockTransaction))
        {
            lockCommand.Parameters.AddWithValue("key", MtaStsCheckLeaderLockKey);
            acquired = (bool)(await lockCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        if (!acquired)
        {
            _logger.LogDebug("Another instance already holds the MTA-STS check lock for this cycle; skipping.");
            return;
        }

        try
        {
            var anyUpdated = false;

            // A domain disabled since the last cycle (MtaStsEnabled flipped false, e.g. from the
            // domain detail page) never matches the staleness query below, since that query only
            // looks at enabled domains - without this pass, an Azure custom domain binding would
            // stay orphaned forever once a customer turns hosting off.
            var disabledDomains = await context.Domains
                .Where(d => !d.MtaStsEnabled && d.MtaStsStatus != MtaStsStatus.NotConfigured)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var domain in disabledDomains)
            {
                try
                {
                    await hostProvisioner.TeardownAsync(domain.Name, cancellationToken).ConfigureAwait(false);
                    domain.MtaStsStatus = MtaStsStatus.NotConfigured;
                    domain.MtaStsCheckDetail = null;
                    domain.MtaStsCheckedUtc = DateTimeOffset.UtcNow;
                    anyUpdated = true;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "MTA-STS teardown failed for {Domain}; will retry next cycle.", domain.Name);
                }
            }

            var fastCutoff = DateTimeOffset.UtcNow.AddMinutes(-15);
            var slowCutoff = DateTimeOffset.UtcNow.AddHours(-24);

            var staleDomains = await context.Domains
                .Where(d => d.MtaStsEnabled && (
                    (d.MtaStsStatus == MtaStsStatus.Active && (d.MtaStsCheckedUtc == null || d.MtaStsCheckedUtc < slowCutoff
                        || d.MtaStsCheckFailedUtc > d.MtaStsCheckedUtc)) ||
                    (d.MtaStsStatus != MtaStsStatus.Active && (d.MtaStsCheckedUtc == null || d.MtaStsCheckedUtc < fastCutoff))))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var domain in staleDomains)
            {
                try
                {
                    await RunSingleMtaStsCheckAsync(domain, dnsVerifier, servingVerifier, hostProvisioner, hostingHostname, cancellationToken, _logger).ConfigureAwait(false);
                    anyUpdated = true;
                }
                catch (Exception ex)
                {
                    anyUpdated = true;
                    _logger.LogWarning(ex, "MTA-STS check failed for {Domain}; will retry next cycle.", domain.Name);
                }
            }

            if (anyUpdated)
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            await lockTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One domain's transition through the state machine described in the design spec.
    /// PendingDns only ever needs the DNS check; PendingCertificate/Active/Failed all funnel
    /// through the same provisioner-then-serving-check path, since that path is what both moves a
    /// domain forward and detects a regression on one that was already Active. internal (not
    /// private) so DomainMtaStsPanel.razor's manual "recheck now" action can call it directly - see
    /// RunSingleDmarcCheckAsync's remarks for why a manual recheck reuses the batch cycle's exact
    /// per-domain logic instead of duplicating it.</summary>
    internal static async Task RunSingleMtaStsCheckAsync(
        Domain domain,
        IMtaStsDnsVerifier dnsVerifier,
        IMtaStsServingVerifier servingVerifier,
        IMtaStsHostProvisioner hostProvisioner,
        string hostingHostname,
        CancellationToken cancellationToken,
        ILogger? logger = null)
    {
        var (status, detail, checkedUtc) = (domain.MtaStsStatus, domain.MtaStsCheckDetail, domain.MtaStsCheckedUtc);
        try
        {
            await RunSingleMtaStsCheckCoreAsync(domain, dnsVerifier, servingVerifier, hostProvisioner, hostingHostname, cancellationToken, logger).ConfigureAwait(false);
            domain.MtaStsCheckFailedUtc = null;
        }
        catch (Exception)
        {
            domain.MtaStsStatus = status;
            domain.MtaStsCheckDetail = detail;
            domain.MtaStsCheckedUtc = checkedUtc;
            domain.MtaStsCheckFailedUtc = DateTimeOffset.UtcNow;
            throw;
        }
    }

    private static async Task RunSingleMtaStsCheckCoreAsync(
        Domain domain,
        IMtaStsDnsVerifier dnsVerifier,
        IMtaStsServingVerifier servingVerifier,
        IMtaStsHostProvisioner hostProvisioner,
        string hostingHostname,
        CancellationToken cancellationToken,
        ILogger? logger)
    {
        if (domain.MtaStsStatus == MtaStsStatus.PendingDns)
        {
            var dnsResult = (await dnsVerifier.VerifyAsync(domain.Name, hostingHostname, cancellationToken).ConfigureAwait(false)).Result;
            switch (dnsResult)
            {
                case MtaStsDnsVerificationResult.Resolved:
                    domain.MtaStsStatus = MtaStsStatus.PendingCertificate;
                    domain.MtaStsCheckDetail = null;
                    break;
                case MtaStsDnsVerificationResult.PointsElsewhere:
                    domain.MtaStsCheckDetail = $"mta-sts.{domain.Name} resolves, but not to {hostingHostname}. Change its CNAME to point at {hostingHostname}; Push DNS Records does it where your DNS provider is supported.";
                    break;
                default:
                    domain.MtaStsCheckDetail = $"Waiting for mta-sts.{domain.Name} to resolve to {hostingHostname}. Add that CNAME at your DNS provider if you have not; Push DNS Records does it where supported. DNS changes can take a few minutes to appear.";
                    break;
            }

            domain.MtaStsCheckedUtc = DateTimeOffset.UtcNow;
            return;
        }

        // PendingCertificate, Active, or Failed: ensure provisioning has been requested (a no-op
        // on Caddy, an ARM call on Azure), then run the one check that works identically on both
        // targets - does the public URL actually serve the expected policy?
        try
        {
            await hostProvisioner.EnsureProvisionedAsync(domain.Name, cancellationToken).ConfigureAwait(false);
        }
        catch (MtaStsCertificatePendingException pending)
        {
            // Not a failure: the host is still issuing the certificate, and this check runs again soon.
            domain.MtaStsStatus = MtaStsStatus.PendingCertificate;
            domain.MtaStsCheckDetail = pending.Message;
            domain.MtaStsCheckedUtc = DateTimeOffset.UtcNow;
            return;
        }
        catch (Exception ex)
        {
            // The person sees the short reason and what to do; the full exception (Azure's request ID included) is for the log.
            logger?.LogWarning(ex, "MTA-STS provisioning failed for {Domain}.", domain.Name);
            domain.MtaStsStatus = MtaStsStatus.Failed;
            domain.MtaStsCheckDetail = await DescribeMovedCnameAsync(domain, dnsVerifier, hostingHostname, cancellationToken).ConfigureAwait(false)
                ?? $"Provisioning failed: {MtaStsProvisioningError.Describe(ex, $"mta-sts.{domain.Name}")}";
            domain.MtaStsCheckedUtc = DateTimeOffset.UtcNow;
            return;
        }

        var expectedPolicyText = MtaStsPolicyRenderer.Render(domain.MtaStsMode, domain.MtaStsMxHosts, domain.MtaStsMaxAgeSeconds);
        var isServing = await servingVerifier.IsServingCorrectlyAsync(domain.Name, expectedPolicyText, cancellationToken).ConfigureAwait(false);

        if (isServing)
        {
            domain.MtaStsStatus = MtaStsStatus.Active;
            domain.MtaStsCheckDetail = null;
        }
        else
        {
            // Not serving. The most useful thing to say is whether the CNAME still points here: after a
            // deployment is rebuilt its hostname can change, and every customer's record is then stale.
            var movedCname = await DescribeMovedCnameAsync(domain, dnsVerifier, hostingHostname, cancellationToken).ConfigureAwait(false);
            if (domain.MtaStsStatus == MtaStsStatus.Active)
            {
                // Was working, isn't now - a regression, not an onboarding wait state.
                domain.MtaStsStatus = MtaStsStatus.Failed;
                domain.MtaStsCheckDetail = movedCname ?? $"mta-sts.{domain.Name} stopped serving the expected policy. Check that dotMARC is running and its certificate is still valid; the CNAME still points here, so that is not the cause. dotMARC keeps checking and clears this once the policy is served again.";
            }
            else if (domain.MtaStsStatus == MtaStsStatus.Failed)
            {
                domain.MtaStsCheckDetail = movedCname ?? domain.MtaStsCheckDetail;
            }
            else if (movedCname is not null)
            {
                // Waiting for a certificate, but the CNAME has gone: back to waiting for DNS.
                domain.MtaStsStatus = MtaStsStatus.PendingDns;
                domain.MtaStsCheckDetail = movedCname;
            }
            else
            {
                domain.MtaStsStatus = MtaStsStatus.PendingCertificate;
                domain.MtaStsCheckDetail = "Waiting for the certificate to be issued. Nothing to do: this usually takes a few minutes and dotMARC checks again automatically.";
            }
        }

        domain.MtaStsCheckedUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>Explains a failed check when the domain's mta-sts CNAME no longer points at this
    /// deployment: it was removed, or it points somewhere else (typically the old hostname after the
    /// deployment was rebuilt). Returns null when the CNAME is fine or when the lookup itself
    /// failed, so a transient DNS problem never replaces a real status with a guess.</summary>
    internal static async Task<string?> DescribeMovedCnameAsync(
        Domain domain,
        IMtaStsDnsVerifier dnsVerifier,
        string hostingHostname,
        CancellationToken cancellationToken)
    {
        MtaStsDnsVerification verification;
        try
        {
            verification = await dnsVerifier.VerifyAsync(domain.Name, hostingHostname, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return null;
        }

        var azureNote = hostingHostname.EndsWith(".azurecontainerapps.io", StringComparison.OrdinalIgnoreCase)
            ? " (and the asuid ownership TXT record on Azure)"
            : "";
        return verification.Result switch
        {
            MtaStsDnsVerificationResult.PointsElsewhere =>
                $"mta-sts.{domain.Name} points at {verification.CurrentTarget}, not at {hostingHostname}. " +
                $"If dotMARC was redeployed its hostname may have changed. Update the CNAME{azureNote}; Push DNS Records does it where your DNS provider is supported.",
            MtaStsDnsVerificationResult.NotFound =>
                $"mta-sts.{domain.Name} has no CNAME record. Add one pointing at {hostingHostname}; Push DNS Records does it where your DNS provider is supported.",
            _ => null
        };
    }

    /// <summary>Writes one PollCycle row for a cycle that actually ran (never for one skipped due
    /// to the leader lock - see RunPollCycleAsync). Rollup of stale rows happens here too, inline,
    /// rather than as a separate scheduled job - see RollUpStalePollCyclesAsync.</summary>
    private static async Task RecordPollCycleAsync(DotMarcDbContext context, PollCycleCounts counts, bool succeeded, string? errorMessage, CancellationToken cancellationToken)
    {
        context.PollCycles.Add(new PollCycle
        {
            PolledUtc = DateTimeOffset.UtcNow,
            MessagesChecked = counts.MessagesChecked,
            ReportsParsed = counts.ReportsParsed,
            ParseFailures = counts.ParseFailures,
            Succeeded = succeeded,
            ErrorMessage = errorMessage
        });
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await RollUpStalePollCyclesAsync(context, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Folds any PollCycle row belonging to a UTC calendar day more than 7 days in the
    /// past into that day's PollCycleDailySummary, then deletes the raw rows. internal (not
    /// private) so tests can call it directly against hand-seeded, backdated rows - the only
    /// production caller, RecordPollCycleAsync, always writes PolledUtc as "now," so there's no
    /// other way to exercise the &gt;7-day-old path deterministically. Anchored to a calendar-day
    /// boundary rather than a rolling timestamp: a day is only eligible once every one of its rows
    /// is already more than 7 days old, so it's only ever rolled up once, with nothing to merge
    /// across passes.</summary>
    internal static async Task RollUpStalePollCyclesAsync(DotMarcDbContext context, CancellationToken cancellationToken = default)
    {
        var cutoffUtc = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(-7);

        var staleRows = await context.PollCycles
            .Where(p => p.PolledUtc < cutoffUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (staleRows.Count == 0)
        {
            return;
        }

        foreach (var group in staleRows.GroupBy(p => DateOnly.FromDateTime(p.PolledUtc.UtcDateTime)))
        {
            var summary = await context.PollCycleDailySummaries
                .SingleOrDefaultAsync(s => s.Date == group.Key, cancellationToken)
                .ConfigureAwait(false);

            if (summary is null)
            {
                summary = new PollCycleDailySummary { Date = group.Key };
                context.PollCycleDailySummaries.Add(summary);
            }

            summary.TotalCycles += group.Count();
            summary.SuccessfulCycles += group.Count(p => p.Succeeded);
            summary.FailedCycles += group.Count(p => !p.Succeeded);
            summary.TotalMessagesChecked += group.Sum(p => p.MessagesChecked);
            summary.TotalReportsParsed += group.Sum(p => p.ReportsParsed);
            summary.TotalParseFailures += group.Sum(p => p.ParseFailures);
        }

        context.PollCycles.RemoveRange(staleRows);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<PollCycleCounts> PollOnceAsync(IGraphMailboxClient graphClient, DotMarcDbContext context, CancellationToken cancellationToken)
    {
        var messages = await graphClient.GetUnreadMessagesAsync(cancellationToken).ConfigureAwait(false);

        var reportsParsed = 0;
        var parseFailures = 0;

        foreach (var message in messages)
        {
            if (!message.HasAttachments)
            {
                continue;
            }

            var alreadyProcessed = await context.ProcessedMessages.AnyAsync(m => m.GraphMessageId == message.Id, cancellationToken).ConfigureAwait(false);
            if (alreadyProcessed)
            {
                // Already turned into a Report on an earlier poll; Graph's isRead flag just hasn't
                // caught up (e.g. a prior MarkAsReadAsync attempt failed). Retry only the cheap
                // mark-as-read call - the ProcessedMessage row already proves re-fetching and
                // re-parsing the attachment would be wasted work.
                try
                {
                    await graphClient.MarkAsReadAsync(message.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception markReadEx)
                {
                    _logger.LogWarning(markReadEx, "Message {MessageId} was already processed; retrying mark-as-read failed again.", message.Id);
                }
                continue;
            }

            try
            {
                await ProcessMessageAsync(graphClient, context, message, cancellationToken).ConfigureAwait(false);
                reportsParsed++;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse message {MessageId}; leaving unread for retry.", message.Id);

                // A prior SaveChangesAsync failure earlier in this method (e.g. inside
                // StoreReportAsync) can leave half-built Domain/Report/ReportRecord entities
                // tracked as Added on this shared context. Without clearing the tracker first, the
                // save below would re-attempt those leftover entities alongside the ParseFailure
                // and could throw again here, uncaught, aborting the rest of the poll cycle.
                context.ChangeTracker.Clear();
                await RecordParseFailureAsync(context, message.Id, ex.Message, cancellationToken).ConfigureAwait(false);
                parseFailures++;
            }
        }

        return new PollCycleCounts(messages.Count, reportsParsed, parseFailures);
    }

    private async Task ProcessMessageAsync(IGraphMailboxClient graphClient, DotMarcDbContext context, MailboxMessage message, CancellationToken cancellationToken)
    {
        var attachments = await graphClient.GetAttachmentsAsync(message.Id, cancellationToken).ConfigureAwait(false);
        if (attachments.Count == 0)
        {
            throw new InvalidDataException("Message has no attachments despite hasAttachments=true.");
        }

        // A message may carry more than one attachment; the first one that decompresses and
        // parses successfully is treated as the report. Any earlier attachment that fails is
        // simply not the report (e.g. an inline logo image) - only the message as a whole failing
        // to yield any valid report is a genuine ParseFailure.
        Exception? lastError = null;
        foreach (var attachment in attachments)
        {
            try
            {
                var decompressed = ReportDecompressor.Decompress(attachment.ContentBytes);
                var parsed = DmarcReportParser.Parse(decompressed);
                if (parsed.SchemaProblems.Count > 0)
                {
                    _logger.LogWarning("Report {ReportId} from {ReportingOrg} for {Domain} doesn't match the DMARC schema, but has everything dotMARC uses, so it was stored: {SchemaProblems}",
                        parsed.ReportId, parsed.ReportingOrg, parsed.Domain, string.Join(" ", parsed.SchemaProblems));
                }

                var (domain, reasonBreakdown) = await StoreReportAsync(context, parsed, System.Text.Encoding.UTF8.GetString(decompressed), cancellationToken).ConfigureAwait(false);
                await RecordProcessedMessageAsync(context, message.Id, cancellationToken).ConfigureAwait(false);

                if (_alertingService is not null)
                {
                    await _alertingService.ResolveDomainAlertAsync(domain.Name, cancellationToken).ConfigureAwait(false);

                    if (DomainBaselineResolver.OperationalSending(domain))
                    {
                        await _alertingService.FlagUnexpectedActivityForNullRoutedDomainAsync(domain.Name, reasonBreakdown, cancellationToken).ConfigureAwait(false);
                    }
                }

                // The report is safely committed and recorded as processed at this point - a
                // failure here won't cause re-fetching/re-parsing on the next poll (see
                // PollOnceAsync's ProcessedMessages check), only a cheap mark-as-read retry. Marking
                // the message read is a separate Graph call - a failure here is NOT an unparseable
                // message, so it must not fall into the ParseFailure path below.
                try
                {
                    await graphClient.MarkAsReadAsync(message.Id, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception markReadEx)
                {
                    _logger.LogWarning(markReadEx,
                        "Report for message {MessageId} was stored successfully, but marking it read failed. " +
                        "It will be retried next poll without re-parsing.",
                        message.Id);
                }

                return;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new InvalidDataException("No attachment could be parsed as a DMARC report.");
    }

    private async Task<(Domain Domain, ReasonBreakdown ReasonBreakdown)> StoreReportAsync(DotMarcDbContext context, ParsedReport parsed, string rawXml, CancellationToken cancellationToken)
    {
        var domain = await context.Domains.WithBaselineExpectations().AsSplitQuery()
            .SingleOrDefaultAsync(d => d.Name == parsed.Domain, cancellationToken).ConfigureAwait(false);
        if (domain is null)
        {
            var nextSortOrder = (await context.Domains.MaxAsync(d => (int?)d.SortOrder, cancellationToken).ConfigureAwait(false) ?? -1) + 1;
            domain = new Domain { Name = parsed.Domain, FirstSeenUtc = DateTimeOffset.UtcNow, SortOrder = nextSortOrder };
            context.Domains.Add(domain);
        }

        // domain.Id is only non-zero for an already-persisted domain (EF Core leaves the CLR
        // property at its default until SaveChanges assigns the real value), so a brand-new
        // domain can never already have a report - skip the lookup for that case.
        var isDuplicate = domain.Id != 0 && await context.Reports.AnyAsync(
            r => r.DomainId == domain.Id && r.ReportingOrg == parsed.ReportingOrg && r.ReportId == parsed.ReportId,
            cancellationToken).ConfigureAwait(false);

        if (isDuplicate)
        {
            // Same report already stored from an earlier attempt at this message (see the
            // MarkAsReadAsync-failure handling in ProcessMessageAsync). Nothing to insert - the
            // caller still retries marking the message read.
            return (domain, new ReasonBreakdown(0, 0, 0, 0));
        }

        domain.LastReportReceivedUtc = DateTimeOffset.UtcNow;

        var report = new Report
        {
            Domain = domain,
            ReportingOrg = parsed.ReportingOrg,
            ReportId = parsed.ReportId,
            DateRangeBeginUtc = parsed.DateRangeBeginUtc,
            DateRangeEndUtc = parsed.DateRangeEndUtc,
            RawXml = rawXml,
            ReceivedUtc = DateTimeOffset.UtcNow
        };

        foreach (var record in parsed.Records)
        {
            var reportRecord = new ReportRecord
            {
                SourceIp = record.SourceIp,
                MessageCount = record.MessageCount,
                Disposition = Enum.Parse<DispositionResult>(record.Disposition),
                SpfResult = Enum.Parse<AuthResult>(record.SpfResult),
                DkimResult = Enum.Parse<AuthResult>(record.DkimResult),
                HeaderFrom = record.HeaderFrom
            };

            foreach (var detail in record.AuthDetails)
            {
                reportRecord.AuthDetails.Add(new ReportRecordAuthDetail
                {
                    Mechanism = detail.Mechanism,
                    Domain = detail.Domain,
                    Result = detail.Result,
                    Selector = detail.Selector,
                    Scope = detail.Scope,
                    HumanResult = detail.HumanResult
                });
            }

            foreach (var reason in record.OverrideReasons)
            {
                reportRecord.OverrideReasons.Add(new ReportRecordPolicyOverrideReason
                {
                    Type = reason.Type,
                    Comment = reason.Comment
                });
            }

            report.Records.Add(reportRecord);
        }

        // A newly-ingested report already has its detail captured above, so it never needs the
        // historical backfill cycle (Task 5) to touch it - only pre-existing reports from before
        // this feature shipped start with this null.
        report.AuthDetailBackfilledUtc = DateTimeOffset.UtcNow;

        context.Reports.Add(report);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (domain, DomainStatistics.GetReasonBreakdown([report]));
    }

    private static async Task StoreTlsrptReportAsync(DotMarcDbContext context, ParsedTlsrptReport parsed, CancellationToken cancellationToken)
    {
        var domain = await context.Domains.SingleOrDefaultAsync(item => item.Name == parsed.Domain, cancellationToken).ConfigureAwait(false);
        if (domain is null)
        {
            var nextSortOrder = (await context.Domains.MaxAsync(item => (int?)item.SortOrder, cancellationToken).ConfigureAwait(false) ?? -1) + 1;
            domain = new Domain { Name = parsed.Domain, FirstSeenUtc = DateTimeOffset.UtcNow, SortOrder = nextSortOrder };
            context.Domains.Add(domain);
        }

        var isDuplicate = domain.Id != 0 && await context.TlsrptReports.AnyAsync(report => report.DomainId == domain.Id && report.ReportingOrg == parsed.ReportingOrg && report.ReportId == parsed.ReportId, cancellationToken).ConfigureAwait(false);
        if (isDuplicate)
        {
            return;
        }

        var report = new TlsrptReport
        {
            Domain = domain,
            ReportingOrg = parsed.ReportingOrg,
            ReportId = parsed.ReportId,
            DateRangeBeginUtc = parsed.DateRangeBeginUtc,
            DateRangeEndUtc = parsed.DateRangeEndUtc,
            RawJson = System.Text.Json.JsonSerializer.Serialize(parsed),
            ReceivedUtc = DateTimeOffset.UtcNow
        };
        foreach (var policy in parsed.Policies)
        {
            var storedPolicy = new TlsrptReportPolicy
            {
                PolicyType = policy.PolicyType,
                PolicyDomain = policy.PolicyDomain,
                SuccessfulSessionCount = policy.SuccessfulSessionCount,
                FailedSessionCount = policy.FailedSessionCount
            };
            foreach (var failure in policy.FailureDetails)
            {
                storedPolicy.FailureDetails.Add(new TlsrptFailureDetail { ResultType = failure.ResultType, FailedSessionCount = failure.FailedSessionCount, ReceivingMxHostname = failure.ReceivingMxHostname, FailureReasonCode = failure.FailureReasonCode, AdditionalInformation = failure.AdditionalInformation });
            }
            report.Policies.Add(storedPolicy);
        }
        context.TlsrptReports.Add(report);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records that a mailbox message has been successfully turned into a stored Report,
    /// so PollOnceAsync can skip re-fetching and re-parsing it on a later poll if Graph's isRead
    /// flag never got set (see <see cref="ProcessedMessage"/>). Also clears any ParseFailure row
    /// left over from an earlier failed attempt at this same message - otherwise a message that
    /// failed once and later succeeded would keep showing as "unparseable" on the Parse Failures
    /// page forever, even though it's since been stored correctly.</summary>
    private static async Task RecordProcessedMessageAsync(DotMarcDbContext context, string graphMessageId, CancellationToken cancellationToken)
    {
        context.ProcessedMessages.Add(new ProcessedMessage { GraphMessageId = graphMessageId, ProcessedUtc = DateTimeOffset.UtcNow });

        var staleFailure = await context.ParseFailures
            .SingleOrDefaultAsync(f => f.GraphMessageId == graphMessageId, cancellationToken)
            .ConfigureAwait(false);
        if (staleFailure is not null)
        {
            context.ParseFailures.Remove(staleFailure);
        }

        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505" })
        {
            // Another attempt at this same message (e.g. a retried poll racing this one) already
            // recorded it first - same outcome either way, nothing further to do.
            context.ChangeTracker.Clear();
        }
    }

    /// <summary>Inserts a new ParseFailure row for a never-before-failed message, or updates the
    /// existing row's attempt count/reason/timestamp for a repeat failure - keeps a permanently
    /// unparseable message from growing a new row every poll cycle forever (see
    /// <see cref="ParseFailure"/>). No auto-give-up policy here: the message is retried
    /// indefinitely, only the bookkeeping row is deduplicated.</summary>
    private static async Task RecordParseFailureAsync(DotMarcDbContext context, string graphMessageId, string reason, CancellationToken cancellationToken)
    {
        var existing = await context.ParseFailures
            .SingleOrDefaultAsync(f => f.GraphMessageId == graphMessageId, cancellationToken)
            .ConfigureAwait(false);

        if (existing is null)
        {
            context.ParseFailures.Add(new ParseFailure
            {
                GraphMessageId = graphMessageId,
                Reason = reason,
                AttemptCount = 1,
                LastAttemptedUtc = DateTimeOffset.UtcNow
            });
        }
        else
        {
            existing.AttemptCount++;
            existing.Reason = reason;
            existing.LastAttemptedUtc = DateTimeOffset.UtcNow;
        }

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
