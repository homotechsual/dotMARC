using DotMarc.Tests.Internal;
using DotMarc.Data;
using DotMarc.Baselines;
using DotMarc.Portal;
using DotMarc.Notifications;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DotMarc.Tests.Components;

/// <summary>Pages anyone can open without signing in are rendered statically: a signed-out visitor can't open a Blazor
/// circuit, so an interactive page would only fail to start one (the browser gets the sign-in page's HTML where it
/// expects JSON).</summary>
[Collection("Postgres")]
public sealed class StaticPagesTests : IAsyncLifetime
{
    // Blazor marks where an interactive server component starts with a comment carrying this.
    private const string InteractiveServerMarker = "\"type\":\"server\"";

    private readonly PostgresContainerFixture _fixture;
    private IAsyncDisposable? _cleanup;
    private WebApplicationFactory<Program>? _factory;

    public StaticPagesTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        (var connectionString, _cleanup) = await _fixture.CreateDatabaseAsync();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DotMarc", connectionString);
            builder.UseSetting("Demo:Enabled", "true");
        });
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        if (_cleanup is not null)
        {
            await _cleanup.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("/demo")]
    [InlineData("/AccessDenied")]
    [InlineData("/SignInProblem?reason=admin-consent&code=AADSTS65001")]
    public async Task APageForSignedOutVisitors_DoesntStartACircuit(string path)
    {
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var html = await client.GetStringAsync(path);

        Assert.DoesNotContain(InteractiveServerMarker, html);
    }

    [Fact]
    public async Task ASignedInPage_IsStillInteractive()
    {
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await client.PostAsync("/demo/sign-in/admin", content: null);

        var html = await client.GetStringAsync("/dashboard");

        Assert.Contains(InteractiveServerMarker, html);
    }

    [Fact]
    public async Task BaselineUpgradeNoticeIsVisibleOnlyToUnrestrictedManagersWhileReviewIsPending()
    {
        using var admin = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await admin.PostAsync("/demo/sign-in/admin", content: null);
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<DotMarcDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var baseline = await db.DomainBaselines.SingleAsync(b => b.SystemIntentProfile == DomainIntentProfile.Active);
            baseline.NeedsRecommendationReview = true;
            await db.SaveChangesAsync();
        }

        var dashboard = await admin.GetStringAsync("/dashboard");
        Assert.Contains("Updated domain baseline recommendations are ready for review", dashboard);
        var baselines = await admin.GetStringAsync("/baselines/domain");
        Assert.Contains("Updated baseline recommendations are available", baselines);
        Assert.Contains("Review", baselines);

        using var viewer = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await viewer.PostAsync("/demo/sign-in/viewer", content: null);
        Assert.DoesNotContain("Updated domain baseline recommendations are ready for review", await viewer.GetStringAsync("/dashboard"));
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var role = await db.Roles.SingleAsync(r => r.Name == "Viewer");
            role.Permissions = [.. role.Permissions, Permission.BaselinesManage];
            await db.SaveChangesAsync();
        }
        Assert.True((await viewer.GetAsync("/baselines/domain")).IsSuccessStatusCode);
        Assert.DoesNotContain("Updated domain baseline recommendations are ready for review", await viewer.GetStringAsync("/dashboard"));

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var baseline = await db.DomainBaselines.SingleAsync(b => b.SystemIntentProfile == DomainIntentProfile.Active);
            baseline.NeedsRecommendationReview = false;
            await db.SaveChangesAsync();
        }
        Assert.DoesNotContain("Updated domain baseline recommendations are ready for review", await admin.GetStringAsync("/dashboard"));
    }

    [Theory]
    [InlineData(DomainIntentProfile.Active, true, null, "enabled", "yes (Domain baseline)", true)]
    [InlineData(DomainIntentProfile.Parked, true, null, "enabled", "no (Domain baseline)", false)]
    [InlineData(DomainIntentProfile.Alias, true, true, "enabled", "yes (Domain override)", true)]
    [InlineData(DomainIntentProfile.Active, false, true, "disabled", "yes (Domain override)", false)]
    public async Task DomainOverview_DistinguishesMonitoringFromEffectiveReportExpectation(
        DomainIntentProfile profile, bool monitored, bool? reportOverride, string monitoringLabel, string reportsLabel, bool reportsExpected)
    {
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await client.PostAsync("/demo/sign-in/admin", content: null);
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<DotMarcDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        var domain = await db.Domains.WithBaselineExpectations().SingleAsync(candidate => candidate.Name == "aurora-retail.example");
        domain.DomainBaseline = await db.DomainBaselines.SingleAsync(baseline => baseline.SystemIntentProfile == profile);
        domain.IsMonitored = monitored;
        domain.ExpectRegularReportsOverride = reportOverride;
        await db.SaveChangesAsync();
        Assert.Equal(reportsExpected, DomainBaselineResolver.OperationalExpectRegularReports(domain));

        var html = await client.GetStringAsync("/domains/aurora-retail.example");

        Assert.Contains($"monitoring: {monitoringLabel}; regular reports: {reportsLabel}", html);
        Assert.Contains($"Assignment: {profile}", html);
        Assert.Contains("Edit baseline", html);
        if (!monitored)
            Assert.Contains("regular reports are not expected while monitoring is off", html);
    }

    [Theory]
    [InlineData(false, "[Demo]")]
    [InlineData(true, "[Next]")]
    public async Task SignedOutPage_TitleStartsWithTheBuildLabel(bool next, string prefix)
    {
        await using var factory = _factory!.WithWebHostBuilder(builder =>
            builder.UseSetting("DevBuild:Enabled", next ? "true" : "false"));
        using var client = factory.CreateClient();

        var html = await client.GetStringAsync("/demo");

        Assert.Contains($"<title>{prefix} dotMARC - Demo Sign In</title>", html);
        Assert.DoesNotContain(InteractiveServerMarker, html);
    }

    [Theory]
    [InlineData(false, "admin", "/dashboard", "[Demo] dotMARC - Dashboard")]
    [InlineData(true, "admin", "/dashboard", "[Next] dotMARC - Dashboard")]
    [InlineData(false, "client", "/portal", "[Demo] Your domains - Example MSP")]
    [InlineData(true, "client", "/portal", "[Next] Your domains - Example MSP")]
    public async Task SignedInPage_TitleKeepsItsContentAndPortalBrand(bool next, string persona, string path, string expected)
    {
        await using var factory = _factory!.WithWebHostBuilder(builder =>
            builder.UseSetting("DevBuild:Enabled", next ? "true" : "false"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await client.PostAsync("/demo/sign-in/admin", content: null);

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<DotMarcDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var settings = await BrandingSettingsService.GetAsync(context);
        settings.ProductName = "Example MSP";
        await BrandingSettingsService.SaveAsync(context, TestActors.Admin, settings);
        await client.PostAsync($"/demo/sign-in/{persona}", content: null);

        var html = await client.GetStringAsync(path);

        Assert.Contains($"<title>{expected}</title>", html);
        Assert.Contains(InteractiveServerMarker, html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alerts_LinkToExistingDomains_ButNotSystemOrRemovedSubjects(bool resolved)
    {
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await client.PostAsync("/demo/sign-in/admin", content: null);

        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<DotMarcDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        context.AlertEvents.RemoveRange(await context.AlertEvents.ToListAsync());
        context.AlertEvents.AddRange(
            Alert("aurora-retail.example", AlertTypes.MissedReport),
            Alert("removed.example", AlertTypes.MissedReport),
            Alert("PSA: NinjaOne", AlertTypes.PsaConnectionLost));
        await context.SaveChangesAsync();

        var html = await client.GetStringAsync("/alerts");

        Assert.Contains("href=\"/domains/aurora-retail.example\"", html);
        Assert.DoesNotContain("href=\"/domains/removed.example\"", html);
        Assert.DoesNotContain("href=\"/domains/PSA", html);
        Assert.Contains("removed.example", html);
        Assert.Contains("PSA: NinjaOne", html);

        var domainPage = await client.GetAsync("/domains/aurora-retail.example");
        Assert.True(domainPage.IsSuccessStatusCode);
        Assert.Contains("aurora-retail.example", await domainPage.Content.ReadAsStringAsync());

        AlertEvent Alert(string domain, string type) => new()
        {
            DomainName = domain,
            AlertType = type,
            Severity = "Warning",
            Title = "Test alert",
            Message = "Test alert navigation",
            IsResolved = resolved,
            ResolvedUtc = resolved ? DateTimeOffset.UtcNow : null,
        };
    }

    [Theory]
    [InlineData("admin", "/dashboard")]
    [InlineData("client", "/portal")]
    public async Task SponsorLink_InBothLayouts_FollowsTheSavedSetting(string persona, string path)
    {
        const string sponsorUrl = "https://github.com/sponsors/homotechsual";
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await client.PostAsync($"/demo/sign-in/{persona}", content: null);

        var html = await client.GetStringAsync(path);
        Assert.Contains(sponsorUrl, html);
        Assert.Contains("Sponsor the project", html);

        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<DotMarcDbContext>>();
        await using var context = await dbFactory.CreateDbContextAsync();
        var settings = await BrandingSettingsService.GetAsync(context);
        settings.ShowSponsorLink = false;
        await BrandingSettingsService.SaveAsync(context, TestActors.Admin, settings);

        Assert.DoesNotContain(sponsorUrl, await client.GetStringAsync(path));

        settings.ShowSponsorLink = true;
        await BrandingSettingsService.SaveAsync(context, TestActors.Admin, settings);

        Assert.Contains(sponsorUrl, await client.GetStringAsync(path));
    }

    [Fact]
    public async Task SponsorToggle_IsOnTheAdminPage_WithTheSupportReminder()
    {
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await client.PostAsync("/demo/sign-in/admin", content: null);

        var html = await client.GetStringAsync("/branding/settings");

        Assert.Contains("Show sponsor link", html);
        Assert.Contains("Please support the project if", html);
        Assert.Contains("https://github.com/sponsors/homotechsual", html);

        await client.PostAsync("/demo/sign-in/viewer", content: null);
        var response = await client.GetAsync("/branding/settings");
        Assert.False(response.IsSuccessStatusCode);
    }

    [Fact]
    public async Task TheSignInProblemPage_ExplainsMissingAdminConsent_WithAConsentLinkForThisApp()
    {
        await using var factory = _factory!.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("EntraId:TenantId", "contoso-tenant");
            builder.UseSetting("EntraId:ClientId", "client-1");
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var html = await client.GetStringAsync("/SignInProblem?reason=admin-consent&code=AADSTS65001");

        Assert.Contains("administrator", html);
        Assert.Contains("https://login.microsoftonline.com/contoso-tenant/adminconsent?client_id=client-1", html);
        Assert.Contains("AADSTS65001", html);
    }

    [Fact]
    public async Task TheSignInProblemPage_ShowsOnlyACodeThatLooksLikeOne()
    {
        using var client = _factory!.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var html = await client.GetStringAsync("/SignInProblem?reason=other&code=%3Cb%3Ecall%20us%3C%2Fb%3E");

        Assert.DoesNotContain("call us", html);
    }
}
