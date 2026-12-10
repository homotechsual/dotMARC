using DotMarc.Data;
using DotMarc.Graph;
using DotMarc.Ingestion;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotMarc.Tests.Ingestion;

[Collection("Postgres")]
public class PollingServiceTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private string _connectionString = "";
    private IAsyncDisposable? _cleanup;

    public PollingServiceTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        (_connectionString, _cleanup) = await _fixture.CreateDatabaseAsync();
        await using var context = CreateContext();
        await context.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_cleanup is not null)
        {
            await _cleanup.DisposeAsync();
        }
    }

    private DotMarcDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<DotMarcDbContext>()
            .UseNpgsql(_connectionString)
            .Options;
        return new DotMarcDbContext(options);
    }

    private static byte[] GzipOf(string content)
    {
        using var output = new MemoryStream();
        using (var gzip = new System.IO.Compression.GZipStream(output, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            gzip.Write(bytes, 0, bytes.Length);
        }
        return output.ToArray();
    }

    private const string ValidReportXml = """
        <?xml version="1.0" encoding="UTF-8" ?>
        <feedback>
          <report_metadata>
            <org_name>google.com</org_name>
            <email>noreply-dmarc-support@google.com</email>
            <report_id>1</report_id>
            <date_range><begin>1754438400</begin><end>1754524800</end></date_range>
          </report_metadata>
          <policy_published><domain>contoso.io</domain><adkim>r</adkim><aspf>r</aspf><p>quarantine</p><sp>quarantine</sp><pct>100</pct></policy_published>
          <record>
            <row><source_ip>198.51.100.7</source_ip><count>10</count><policy_evaluated><disposition>none</disposition><dkim>pass</dkim><spf>pass</spf></policy_evaluated></row>
            <identifiers><header_from>contoso.io</header_from></identifiers>
            <auth_results><spf><domain>contoso.io</domain><result>pass</result></spf></auth_results>
          </record>
        </feedback>
        """;

        private const string ValidTlsrptReportJson = """
                {
                    "organization-name": "Example Mail",
                    "report-id": "tlsrpt-1",
                    "date-range": { "start-datetime": "2026-09-01T00:00:00Z", "end-datetime": "2026-09-02T00:00:00Z" },
                    "policies": [
                        {
                            "policy": { "policy-type": "sts", "policy-domain": "contoso.io" },
                            "summary": { "total-successful-session-count": 42, "total-failure-session-count": 3 },
                            "failure-details": [
                                { "result-type": "certificate-expired", "failed-session-count": 3, "receiving-mx-hostname": "mail.contoso.io" }
                            ]
                        }
                    ]
                }
                """;

    [Fact]
    public async Task PollOnceAsync_ParsesAndStoresAValidReport_ThenMarksMessageRead()
    {
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ValidReportXml))];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using (var verify = CreateContext())
        {
            var domain = verify.Domains.Include(d => d.Reports).ThenInclude(r => r.Records).Single();
            Assert.Equal("contoso.io", domain.Name);
            Assert.Single(domain.Reports);
            Assert.Single(domain.Reports[0].Records);
        }

        Assert.Contains("msg-1", graphClient.MarkedAsRead);
        Assert.Empty(await CreateContext().ParseFailures.ToListAsync());
    }

    [Fact]
    public async Task PollOnceAsync_StoresAReportThatStraysFromTheSchema_AndLogsWhere()
    {
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report Domain: contoso.example", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip",
            GzipOf(await File.ReadAllTextAsync("Fixtures/out-of-order-report.xml")))];
        var logger = new CapturingLogger<PollingService>();

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, logger);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using (var verify = CreateContext())
        {
            Assert.Single(verify.Reports.Where(report => report.Domain.Name == "contoso.example"));
        }

        Assert.Contains("msg-1", graphClient.MarkedAsRead);
        Assert.Contains(logger.Messages, message => message.Contains("Trellix Email Security Cloud") && message.Contains("policy_published"));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PollOnceAsync_OnlyFlagsUnexpectedActivityForExplicitNoSendingIntent(bool sendingProhibited)
    {
        using (var seed = CreateContext())
        {
            seed.Domains.Add(new Domain
            {
                Name = "contoso.io",
                SendingProhibited = sendingProhibited,
                FirstSeenUtc = DateTimeOffset.UtcNow,
                SpfCheckStatus = SpfCheckStatus.NullSpf
            });
            await seed.SaveChangesAsync();
        }

        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ValidReportXml))];

        var alertingService = new FakeAlertingService();
        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, alertingService, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        Assert.Equal(sendingProhibited, alertingService.FlaggedNullRoutedDomains.Contains("contoso.io"));
    }

    [Fact]
    public async Task PollOnceAsync_DoesNotFlagUnexpectedActivity_ForANormalDomain()
    {
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ValidReportXml))];

        var alertingService = new FakeAlertingService();
        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, alertingService, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        Assert.Empty(alertingService.FlaggedNullRoutedDomains);
    }

    [Fact]
    public async Task RunTlsrptPollCycleAsync_ParsesCompressedReportAndStoresPolicyFailures()
    {
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("tlsrpt-message", "TLS report", true));
        graphClient.Attachments["tlsrpt-message"] =
        [
            new MailboxAttachment("logo.txt", "text/plain", "not a report"u8.ToArray()),
            new MailboxAttachment("report.json.gz", "application/gzip", GzipOf(ValidTlsrptReportJson))
        ];

        using var context = CreateContext();
        var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
        await service.RunTlsrptPollCycleAsync(graphClient, context, "tlsrpt@reports.example", CancellationToken.None);

        using var verify = CreateContext();
        var report = verify.TlsrptReports.Include(item => item.Domain).Include(item => item.Policies).ThenInclude(item => item.FailureDetails).Single();
        Assert.Equal("contoso.io", report.Domain.Name);
        Assert.Equal(42, report.Policies.Single().SuccessfulSessionCount);
        Assert.Equal("certificate-expired", report.Policies.Single().FailureDetails.Single().ResultType);
        Assert.Contains("tlsrpt-message", graphClient.MarkedAsRead);
    }

    [Fact]
    public async Task PollOnceAsync_RecordsParseFailure_AndLeavesMessageUnread_ForUnparseableAttachment()
    {
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-2", "Not a report", true));
        graphClient.Attachments["msg-2"] = [new MailboxAttachment("garbage.xml", "text/xml", "not xml"u8.ToArray())];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using (var verify = CreateContext())
        {
            Assert.Empty(verify.Reports);
            var failure = verify.ParseFailures.Single();
            Assert.Equal("msg-2", failure.GraphMessageId);
        }

        Assert.DoesNotContain("msg-2", graphClient.MarkedAsRead);
    }

    [Fact]
    public async Task PollOnceAsync_SkipsMessagesWithNoAttachments()
    {
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-3", "Unrelated", false));

        using var context = CreateContext();
        var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
        await service.PollOnceAsync(CancellationToken.None);

        Assert.Empty(context.Reports);
        Assert.Empty(context.ParseFailures);
        Assert.DoesNotContain("msg-3", graphClient.MarkedAsRead);
    }

    [Fact]
    public async Task PollOnceAsync_DoesNotDuplicateReport_WhenMarkAsReadFailsAfterStoreSucceeds_AndMessageIsReprocessed()
    {
        // Regression coverage for the review finding: the report is stored, but MarkAsReadAsync
        // (a separate, transient Graph call) fails, so the message stays unread and gets
        // reprocessed on the next poll. That second attempt must not create a second Report row
        // for the same (domain, reporting org, report id).
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ValidReportXml))];
        graphClient.FailMarkAsReadFor.Add("msg-1");

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        // First attempt: report stored, but marking read failed - so it's NOT a ParseFailure, and
        // the message is still considered unread for the next poll.
        using (var verify = CreateContext())
        {
            Assert.Single(verify.Reports);
            Assert.Empty(verify.ParseFailures);
        }
        Assert.DoesNotContain("msg-1", graphClient.MarkedAsRead);

        // Second poll: Graph now succeeds at marking read. The same message (still unread, still
        // carrying the same report) is reprocessed.
        graphClient.FailMarkAsReadFor.Clear();
        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using (var verify = CreateContext())
        {
            Assert.Single(verify.Reports); // still exactly one - no duplicate.
            Assert.Empty(verify.ParseFailures);
        }
        Assert.Contains("msg-1", graphClient.MarkedAsRead);
    }

    [Fact]
    public async Task PollOnceAsync_SkipsReprocessing_ForAMessageAlreadyMarkedProcessed_EvenWhenMarkAsReadKeepsFailing()
    {
        // Regression coverage for the "mark-as-read keeps 403ing forever" case: once a message has
        // produced a stored Report, later polls must not re-fetch or re-parse its attachment just
        // because Graph's isRead flag never got set - only a cheap mark-as-read retry.
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ValidReportXml))];
        graphClient.FailMarkAsReadFor.Add("msg-1");

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using (var verify = CreateContext())
        {
            Assert.Single(verify.Reports);
            Assert.Single(verify.ProcessedMessages);
        }

        // Replace the attachment with something that would fail to parse if the message were
        // reprocessed - proving the second poll skips the fetch/parse path entirely rather than
        // merely tolerating a duplicate.
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("garbage.xml", "text/xml", "not xml"u8.ToArray())];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using (var verify = CreateContext())
        {
            Assert.Single(verify.Reports);
            Assert.Empty(verify.ParseFailures);
        }
        Assert.DoesNotContain("msg-1", graphClient.MarkedAsRead);

        // Third poll: Graph now succeeds at marking read. The skip path still retries it directly.
        graphClient.FailMarkAsReadFor.Clear();
        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        Assert.Contains("msg-1", graphClient.MarkedAsRead);
        using (var verify = CreateContext())
        {
            Assert.Single(verify.Reports);
            Assert.Empty(verify.ParseFailures);
        }
    }

    [Fact]
    public async Task PollOnceAsync_ClearsStaleParseFailure_WhenAPreviouslyFailingMessageLaterSucceeds()
    {
        // Regression coverage: a message that failed once (e.g. transiently, or during a schema
        // migration race) and later succeeds must not keep showing as "unparseable" forever.
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-2", "Not a report", true));
        graphClient.Attachments["msg-2"] = [new MailboxAttachment("garbage.xml", "text/xml", "not xml"u8.ToArray())];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using (var verify = CreateContext())
        {
            Assert.Single(verify.ParseFailures);
        }

        graphClient.Attachments["msg-2"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ValidReportXml))];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using var verify2 = CreateContext();
        Assert.Empty(verify2.ParseFailures);
        Assert.Single(verify2.Reports);
    }

    [Fact]
    public async Task PollOnceAsync_UpdatesExistingParseFailureRow_InsteadOfGrowingUnboundedly_OnRepeatedFailure()
    {
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-2", "Not a report", true));
        graphClient.Attachments["msg-2"] = [new MailboxAttachment("garbage.xml", "text/xml", "not xml"u8.ToArray())];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
            await service.PollOnceAsync(CancellationToken.None);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using var verify = CreateContext();
        var failure = verify.ParseFailures.Single();
        Assert.Equal("msg-2", failure.GraphMessageId);
        Assert.Equal(3, failure.AttemptCount);
    }

    [Fact]
    public async Task PollOnceAsync_MatchesAManuallyAddedDomain_InsteadOfCreatingADuplicate()
    {
        // Regression coverage for the "manage domains" feature: a domain added up front (before
        // any report has arrived for it) must be picked up by its Name when the first real report
        // lands, not treated as unseen and duplicated.
        using (var context = CreateContext())
        {
            await DomainManagementService.AddDomainAsync(context, TestActors.Admin, "contoso.io", CancellationToken.None);
        }

        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ValidReportXml))];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using var verify = CreateContext();
        var domain = verify.Domains.Include(d => d.Reports).Single();
        Assert.Equal("contoso.io", domain.Name);
        Assert.True(domain.IsMonitored);
        Assert.Single(domain.Reports);
    }

    [Fact]
    public async Task PollOnceAsync_AppendsNewlyDiscoveredDomain_AfterExistingCustomOrder()
    {
        using (var context = CreateContext())
        {
            await DomainManagementService.AddDomainAsync(context, TestActors.Admin, "existing-a.com", CancellationToken.None);
            await DomainManagementService.AddDomainAsync(context, TestActors.Admin, "existing-b.com", CancellationToken.None);
            var existing = context.Domains.OrderBy(d => d.Name).ToList();
            await DomainManagementService.ReorderAsync(context, TestActors.Admin, [existing[1].Id, existing[0].Id], CancellationToken.None);
        }

        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ValidReportXml))];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using var verify = CreateContext();
        var newDomain = verify.Domains.Single(d => d.Name == "contoso.io");
        Assert.Equal(2, newDomain.SortOrder);
    }

    private const string ReportWithDetailXml = """
        <?xml version="1.0" encoding="UTF-8" ?>
        <feedback>
          <report_metadata>
            <org_name>google.com</org_name>
            <email>noreply-dmarc-support@google.com</email>
            <report_id>detail-1</report_id>
            <date_range><begin>1754438400</begin><end>1754524800</end></date_range>
          </report_metadata>
          <policy_published><domain>contoso.io</domain><adkim>r</adkim><aspf>r</aspf><p>quarantine</p><sp>quarantine</sp><pct>100</pct></policy_published>
          <record>
            <row>
              <source_ip>203.0.113.50</source_ip>
              <count>12</count>
              <policy_evaluated>
                <disposition>none</disposition><dkim>pass</dkim><spf>fail</spf>
                <reason><type>local_policy</type><comment>arc allowed</comment></reason>
              </policy_evaluated>
            </row>
            <identifiers><header_from>contoso.io</header_from></identifiers>
            <auth_results>
              <spf><domain>envelope.contoso.io</domain><result>fail</result></spf>
              <dkim><domain>contoso.io</domain><result>pass</result><selector>default</selector></dkim>
            </auth_results>
          </record>
        </feedback>
        """;

    private const string NullRoutedRejectReportXml = """
        <?xml version="1.0" encoding="UTF-8" ?>
        <feedback>
          <report_metadata>
            <org_name>google.com</org_name>
            <email>noreply-dmarc-support@google.com</email>
            <report_id>null-routed-1</report_id>
            <date_range><begin>1754438400</begin><end>1754524800</end></date_range>
          </report_metadata>
          <policy_published><domain>contoso.io</domain><adkim>r</adkim><aspf>r</aspf><p>reject</p><sp>reject</sp><pct>100</pct></policy_published>
          <record>
            <row>
              <source_ip>203.0.113.80</source_ip>
              <count>25</count>
              <policy_evaluated><disposition>reject</disposition><dkim>fail</dkim><spf>fail</spf></policy_evaluated>
            </row>
            <identifiers><header_from>contoso.io</header_from></identifiers>
            <auth_results><spf><domain>contoso.io</domain><result>fail</result></spf></auth_results>
          </record>
        </feedback>
        """;

    [Fact]
    public async Task PollOnceAsync_PassesTheNewReportsReasonBreakdown_ToTheNullRoutedFlag()
    {
        using (var seed = CreateContext())
        {
            seed.Domains.Add(new Domain { Name = "contoso.io", SendingProhibited = true, FirstSeenUtc = DateTimeOffset.UtcNow, SpfCheckStatus = SpfCheckStatus.NullSpf });
            await seed.SaveChangesAsync();
        }

        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(NullRoutedRejectReportXml))];

        var alertingService = new FakeAlertingService();
        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, alertingService, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        var breakdown = Assert.Single(alertingService.FlaggedReasonBreakdowns);
        Assert.Equal(25, breakdown.InferredSpfFailure);
        Assert.Equal(25, breakdown.Total);
    }

    [Fact]
    public async Task PollOnceAsync_StoresAuthDetailAndOverrideReasons_AndMarksTheReportBackfilled()
    {
        var graphClient = new FakeGraphMailboxClient();
        graphClient.UnreadMessages.Add(new MailboxMessage("msg-1", "Report domain: contoso.io", true));
        graphClient.Attachments["msg-1"] = [new MailboxAttachment("report.xml.gz", "application/gzip", GzipOf(ReportWithDetailXml))];

        using (var context = CreateContext())
        {
            var service = new PollingService(graphClient, context, NullLogger<PollingService>.Instance);
            await service.PollOnceAsync(CancellationToken.None);
        }

        using (var verify = CreateContext())
        {
            var report = verify.Reports
                .Include(r => r.Records).ThenInclude(rec => rec.AuthDetails)
                .Include(r => r.Records).ThenInclude(rec => rec.OverrideReasons)
                .Single();

            Assert.NotNull(report.AuthDetailBackfilledUtc);

            var record = report.Records.Single();
            Assert.Equal(2, record.AuthDetails.Count);
            Assert.Contains(record.AuthDetails, d => d.Mechanism == DmarcAuthMechanism.Spf && d.Domain == "envelope.contoso.io" && d.Result == DmarcMechanismResult.Fail);
            Assert.Contains(record.AuthDetails, d => d.Mechanism == DmarcAuthMechanism.Dkim && d.Selector == "default" && d.Result == DmarcMechanismResult.Pass);

            var reason = record.OverrideReasons.Single();
            Assert.Equal(DmarcPolicyOverrideType.LocalPolicy, reason.Type);
            Assert.Equal("arc allowed", reason.Comment);
        }
    }
}
