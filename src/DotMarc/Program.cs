using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotMarc.Api;
using DotMarc.Baselines;
using DotMarc.Components.Shared;
using DotMarc.Data;
using DotMarc.Dns;
using DotMarc.DnsPush;
using DotMarc.Graph;
using DotMarc.Ingestion;
using DotMarc.MtaSts;
using DotMarc.Notifications;
using MudBlazor.Services;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Identity.Web;

var builder = WebApplication.CreateBuilder(args);

// The container listens on plain HTTP behind a TLS-terminating reverse proxy (see README) or,
// when deployed to Azure, behind Container Apps' ingress proxy. ASP.NET Core otherwise
// builds the OIDC redirect_uri from the request's own scheme, which is http unless forwarded
// headers are processed - sending http://host/signin-oidc to Entra when https://host/signin-oidc
// is what's registered, breaking sign-in with AADSTS50011.
//
// KnownProxies/KnownIPNetworks default to trusting only loopback, which Container Apps'
// ingress proxy never is (it's never on loopback from the container's perspective, and a
// self-hosted reverse proxy may not be either). The container has no other ingress path in
// either supported deployment model - it is never directly reachable except through that
// trusted front-end - so clearing both restrictions to trust any upstream proxy is safe here.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// SignalR's 32 KB default closed the connection when a domain import was pasted: the text box sends its whole value in
// one message. The import allows 1 MB of pasted text, which JSON escaping can roughly double.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents()
    .AddHubOptions(options => options.MaximumReceiveMessageSize = 2 * DotMarc.DomainImport.CsvImportReader.MaximumBytes + 64 * 1024);
builder.Services.AddMudServices();
builder.Services.AddSingleton<AppTitle>();

var connectionString = builder.Configuration.GetConnectionString("DotMarc") ?? "Host=localhost;Database=dotmarc;Username=dotmarc;Password=dotmarc";

// AddDbContextFactory registers DotMarcDbContext itself as a scoped service too (in addition to
// the singleton IDbContextFactory<DotMarcDbContext>), so this one call covers both consumers:
// PollingService's existing IServiceScopeFactory-based scoped resolution (see the
// [ActivatorUtilitiesConstructor] host constructor below), and Dashboard.razor/DomainDetail.razor,
// which use the factory directly to create a short-lived context per render instead of holding one
// scoped/tracked context for the whole Blazor Server circuit. Do NOT also call AddDbContext here - 
// combined with AddDbContextFactory it creates a scoped/singleton DbContextOptions<T> conflict that
// only surfaces when ASP.NET Core's DI container validates scopes, i.e. in Development
// (WebApplication.CreateBuilder enables ValidateScopes/ValidateOnBuild there): builder.Build()
// throws "Cannot consume scoped service 'DbContextOptions<DotMarcDbContext>' from singleton
// 'IDbContextFactory<DotMarcDbContext>'". Production skips that validation, which is why this
// wasn't caught by a Docker smoke test alone.
builder.Services.AddDbContextFactory<DotMarcDbContext>(options =>
{
    options.UseNpgsql(connectionString);

    // A query that loads two or more collections without .AsSplitQuery() joins them all into one result set, which
    // multiplies rows and is slow on large data. EF only logs that as a warning, so it slipped through more than
    // once. In Development (which is also what the integration test host runs as) it throws instead, so a page
    // that does it fails the first time anyone opens it.
    if (builder.Environment.IsDevelopment())
    {
        options.ConfigureWarnings(warnings => warnings.Throw(RelationalEventId.MultipleCollectionIncludeWarning));
    }
});

// Previously unconfigured - Data Protection fell back to its default (non-durable across
// restarts/redeploys/replicas) key store, which DnsPushStateProtector tolerated only because its
// state is minutes-lived. Secrets stored via DatabaseSecretStore need real durability, the same
// argument that already moved NotificationSettings into Postgres.
builder.Services.AddDataProtection().PersistKeysToDbContext<DotMarcDbContext>();

// DemoDataResetService and the Razor components resolve IOptions<DemoOptions> from the
// container, validated (ResetHourUtc must be 0-23) and checked on start here, same pattern as
// GraphOptions below. The plain local `demoOptions` variable further down is a separate,
// unvalidated read of the same section: it has to stay a plain bind because it's read
// synchronously here, before builder.Build() runs any startup validation, to make early
// branching decisions (skip GraphOptions, register the demo auth scheme, etc.).
builder.Services.AddOptions<DotMarc.Demo.DemoOptions>()
    .Bind(builder.Configuration.GetSection(DotMarc.Demo.DemoOptions.SectionName))
    .ValidateDataAnnotations()
    .ValidateOnStart();

builder.Services.AddOptions<DotMarc.DevBuild.DevBuildOptions>()
    .Bind(builder.Configuration.GetSection(DotMarc.DevBuild.DevBuildOptions.SectionName));

var demoOptions = new DotMarc.Demo.DemoOptions();
builder.Configuration.GetSection(DotMarc.Demo.DemoOptions.SectionName).Bind(demoOptions);

// Recent server log entries, held in memory for the Server logs page. Never captured on a demo
// instance: its visitors can take the Admin persona, and a log holds server internals.
var serverLogStore = new DotMarc.ServerLogs.InMemoryLogStore(isCapturing: !demoOptions.Enabled);
builder.Services.AddSingleton(serverLogStore);
if (serverLogStore.IsCapturing)
{
    builder.Logging.AddProvider(new DotMarc.ServerLogs.InMemoryLoggerProvider(serverLogStore));
}

builder.Services.AddSingleton<PsaTicketService>();
builder.Services.AddSingleton<IPsaTicketService>(services => services.GetRequiredService<PsaTicketService>());
builder.Services.AddSingleton<IAlertingService, AlertingService>();

if (!demoOptions.Enabled)
{
    builder.Services.AddOptions<GraphOptions>()
        .Bind(builder.Configuration.GetSection(GraphOptions.SectionName))
        .ValidateDataAnnotations()
        .ValidateOnStart();

    builder.Services.AddSingleton<IGraphTokenProvider, ConfidentialClientGraphTokenProvider>();

    builder.Services.AddHttpClient<IGraphMailboxClient, GraphMailboxClient>(client =>
    {
        client.BaseAddress = new Uri("https://graph.microsoft.com/v1.0/");
    });

    builder.Services.AddHttpClient<ITlsrptGraphMailboxClient, TlsrptGraphMailboxClient>(client =>
    {
        client.BaseAddress = new Uri("https://graph.microsoft.com/v1.0/");
    });

    // The TLS reports client throws when no TLS reports mailbox is set up, so it's only resolved when one is.
    builder.Services.AddScoped(services => new MailboxAccessCheck(
        services.GetRequiredService<IGraphMailboxClient>(),
        () => services.GetService<ITlsrptGraphMailboxClient>(),
        services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GraphOptions>>()));
}

builder.Services.AddSingleton<DotMarc.Ingestion.PollNowSignal>();

builder.Services.AddHttpClient<IDmarcDnsChecker, DmarcDnsChecker>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<ITlsrptDnsChecker, TlsrptDnsChecker>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

// MTA-STS hosting is opt-in per deployment (see MtaStsOptions), so this section is intentionally
// not validated at startup the way GraphOptions is above - a deployment that never sets
// MtaSts:HostingHostname simply never enables MtaStsEnabled on any domain, and the background
// cycle no-ops without it (see PollingService.RunMtaStsCheckCycleAsync).
builder.Services.Configure<DotMarc.MtaSts.MtaStsOptions>(builder.Configuration.GetSection(DotMarc.MtaSts.MtaStsOptions.SectionName));

builder.Services.AddHttpClient<ITeamsWebhookClient, TeamsWebhookClient>();
builder.Services.AddHttpClient(DotMarc.Email.GraphEmailSender.HttpClientName, client => client.BaseAddress = new Uri("https://graph.microsoft.com/v1.0/"));
builder.Services.AddSingleton<DotMarc.Email.IEmailSenderFactory, DotMarc.Email.EmailSenderFactory>();
builder.Services.AddHttpClient<IGenericWebhookClient, GenericWebhookClient>();
builder.Services.AddHttpClient<ISlackWebhookClient, SlackWebhookClient>();
builder.Services.AddSingleton<IAlertWebhookClient, AlertWebhookClient>();

// KeyVault:VaultUri is only set by infra/main.bicep when enableKeyVaultWrite is true (see
// KeyVault__VaultUri there); every other deployment - including local/Docker Compose - leaves it
// unset and falls back to the Postgres-backed store.
var keyVaultUri = builder.Configuration["KeyVault:VaultUri"];
if (!string.IsNullOrWhiteSpace(keyVaultUri))
{
    builder.Services.AddSingleton(new SecretClient(new Uri(keyVaultUri), new DefaultAzureCredential()));
    builder.Services.AddSingleton<ISecretStore, KeyVaultSecretStore>();
}
else
{
    builder.Services.AddSingleton<ISecretStore, DatabaseSecretStore>();
}

builder.Services.AddSingleton<HaloPsaTokenCache>();
builder.Services.AddSingleton<HaloWebhookActivity>();
builder.Services.AddTransient<DotMarc.Psa.PsaIntegrationTestService>();
builder.Services.AddTransient<DotMarc.Psa.PsaTicketOverrideValidator>();
builder.Services.AddHttpClient<IHaloPsaClient, HaloPsaClient>();
builder.Services.AddHttpClient<DotMarc.Psa.ConnectWise.IConnectWiseClient, DotMarc.Psa.ConnectWise.ConnectWiseClient>();
builder.Services.AddSingleton<DotMarc.Psa.NinjaOne.NinjaOneTokenCache>();
builder.Services.AddSingleton<DotMarc.Psa.NinjaOne.INinjaOneConnectionRecorder, DotMarc.Psa.NinjaOne.NinjaOneConnectionRecorder>();
builder.Services.AddHttpClient<DotMarc.Psa.NinjaOne.INinjaOneClient, DotMarc.Psa.NinjaOne.NinjaOneClient>();
builder.Services.AddSingleton<DotMarc.Psa.NinjaOne.NinjaOneStateProtector>();
builder.Services.AddHttpClient<DotMarc.Psa.NinjaOne.NinjaOneConnector>();
builder.Services.AddSingleton<DotMarc.Psa.Autotask.AutotaskZoneCache>();
builder.Services.AddHttpClient<DotMarc.Psa.Autotask.IAutotaskClient, DotMarc.Psa.Autotask.AutotaskClient>();
builder.Services.AddHttpClient<DotMarc.Psa.SuperOps.ISuperOpsClient, DotMarc.Psa.SuperOps.SuperOpsClient>();
// The demo instance gets a pretend PSA so visitors can see tickets raised and closed; a real install talks to the real ones.
if (demoOptions.Enabled)
{
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider>(services => new DotMarc.Demo.DemoPsaProvider(DotMarc.Psa.PsaKind.HaloPsa, services.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider>(services => new DotMarc.Demo.DemoPsaProvider(DotMarc.Psa.PsaKind.NinjaOne, services.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider>(services => new DotMarc.Demo.DemoPsaProvider(DotMarc.Psa.PsaKind.ConnectWise, services.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider>(services => new DotMarc.Demo.DemoPsaProvider(DotMarc.Psa.PsaKind.Autotask, services.GetRequiredService<TimeProvider>()));
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider>(services => new DotMarc.Demo.DemoPsaProvider(DotMarc.Psa.PsaKind.SuperOps, services.GetRequiredService<TimeProvider>()));
}
else
{
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider, HaloPsaProvider>();
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider, DotMarc.Psa.NinjaOne.NinjaOneProvider>();
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider, DotMarc.Psa.ConnectWise.ConnectWiseProvider>();
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider, DotMarc.Psa.Autotask.AutotaskProvider>();
    builder.Services.AddSingleton<DotMarc.Psa.IPsaProvider, DotMarc.Psa.SuperOps.SuperOpsProvider>();
}
builder.Services.AddScoped<DotMarc.Psa.PsaDirectory>();

// Runs regardless of demo mode: it only reads Domain rows already in the database (no Graph
// mailbox dependency), so it's just as meaningful against seeded demo data as against real
// polled reports.
builder.Services.AddHostedService<PinnedDomainHealthMonitor>();
builder.Services.AddHostedService<DotMarc.Audit.AuditRetentionService>();
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddHostedService<DotMarc.Psa.PsaTicketPoller>();
builder.Services.AddHostedService<DotMarc.Psa.NinjaOne.NinjaOneKeepAliveService>();

builder.Services.AddHttpClient<DotMarc.MtaSts.IMtaStsDnsVerifier, DotMarc.MtaSts.MtaStsDnsVerifier>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.MtaSts.IMxHostsLookup, DotMarc.MtaSts.MxHostsLookup>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

// No fixed BaseAddress: unlike the typed clients above, this one requests a different hostname
// (mta-sts.<domain>) per call, so each request carries its own absolute URI.
builder.Services.AddHttpClient<DotMarc.MtaSts.IMtaStsServingVerifier, DotMarc.MtaSts.MtaStsServingVerifier>();

builder.Services.AddScoped<DotMarc.MtaSts.IMtaStsHostProvisioner>(sp =>
{
    var mtaStsOptions = sp.GetRequiredService<IOptions<DotMarc.MtaSts.MtaStsOptions>>();
    return string.Equals(mtaStsOptions.Value.Provisioner, "Azure", StringComparison.OrdinalIgnoreCase)
        ? new DotMarc.MtaSts.AzureMtaStsHostProvisioner(mtaStsOptions, sp.GetRequiredService<ILogger<DotMarc.MtaSts.AzureMtaStsHostProvisioner>>())
        : new DotMarc.MtaSts.CaddyMtaStsHostProvisioner();
});

builder.Services.AddHttpClient<DotMarc.DnsPush.CloudflareDnsPushProvider>();
builder.Services.AddSingleton<DotMarc.DnsPush.IDnsPushProvider>(sp => sp.GetRequiredService<DotMarc.DnsPush.CloudflareDnsPushProvider>());

builder.Services.AddSingleton<DotMarc.DnsPush.AzureDnsPushProvider>();
builder.Services.AddSingleton<DotMarc.DnsPush.IDnsPushProvider>(sp => sp.GetRequiredService<DotMarc.DnsPush.AzureDnsPushProvider>());

builder.Services.AddHttpClient<DotMarc.DnsPush.GoogleCloudDnsPushProvider>();
builder.Services.AddSingleton<DotMarc.DnsPush.IDnsPushProvider>(sp => sp.GetRequiredService<DotMarc.DnsPush.GoogleCloudDnsPushProvider>());

builder.Services.AddSingleton<DotMarc.DnsPush.IDnsRecordSettingsReader, DotMarc.DnsPush.DnsRecordSettingsReader>();
builder.Services.AddSingleton<DotMarc.Baselines.IDmarcTargetReader, DotMarc.Baselines.DmarcTargetReader>();
builder.Services.AddTransient<DotMarc.DnsPush.IDnsChangeBuilder, DotMarc.DnsPush.MtaStsChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.IDnsChangeBuilder, DotMarc.DnsPush.DmarcChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.IDnsChangeBuilder, DotMarc.DnsPush.DmarcAuthorizationChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.IDnsChangeBuilder, DotMarc.DnsPush.TlsrptChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.IDnsChangeBuilder, DotMarc.DnsPush.SpfChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.IDnsChangeBuilder, DotMarc.DnsPush.MxChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.IDnsChangeBuilder, DotMarc.DnsPush.DkimChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.DmarcChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.TlsrptChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.MtaStsChangeBuilder>();
builder.Services.AddTransient<DotMarc.DnsPush.IDnsChangeBuilder, DotMarc.DnsPush.DomainSetupChangeBuilder>();

builder.Services.AddHttpClient<DotMarc.DnsPush.IDnsProviderDetector, DotMarc.DnsPush.DnsProviderDetector>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.DnsPush.IDmarcTxtLookup, DotMarc.DnsPush.DmarcTxtLookup>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.DnsPush.ITlsrptTxtLookup, DotMarc.DnsPush.TlsrptTxtLookup>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.DnsPush.IDmarcAuthorizationTxtLookup, DotMarc.DnsPush.DmarcAuthorizationTxtLookup>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.Dns.ISpfDnsChecker, DotMarc.Dns.SpfDnsChecker>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.Dns.IMxDnsChecker, DotMarc.Dns.MxDnsChecker>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.Dns.IDkimDnsChecker, DotMarc.Dns.DkimDnsChecker>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.Dns.IMailServiceDetector, DotMarc.Dns.MailServiceDetector>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.Dns.ITxtRecordLookup, DotMarc.Dns.TxtRecordLookup>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});
builder.Services.AddTransient<DotMarc.Dns.SpfLookupCounter>();
builder.Services.AddHttpClient<DotMarc.Dns.IObservedDnsRecordLookup, DotMarc.Dns.TxtRecordLookup>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddHttpClient<DotMarc.MtaSts.IMtaStsCnameLookup, DotMarc.MtaSts.MtaStsCnameLookup>(client =>
{
    client.BaseAddress = new Uri("https://cloudflare-dns.com/");
    client.DefaultRequestHeaders.Add("Accept", "application/dns-json");
});

builder.Services.AddSingleton<DotMarc.DnsPush.DnsPushStateProtector>();
builder.Services.AddSingleton<DotMarc.DnsPush.DnsPushReviewReceiptProtector>();
// Transient, not singleton: it holds the typed HTTP client of the provider detector, which should not live for ever.
builder.Services.AddTransient<DotMarc.DnsPush.DnsPushPlanner>();
builder.Services.AddTransient<DotMarc.DnsPush.DnsPushBatchService>();
builder.Services.AddTransient<DotMarc.Baselines.ManagedGroupDmarcIntent>();
builder.Services.AddTransient<DotMarc.Baselines.ManagedGroupDkimIntent>();
builder.Services.AddSingleton<DotMarc.DnsPush.DnsPushBatchQueue>();
builder.Services.AddTransient<DotMarc.DnsPush.DnsPushBatchCallback>();
builder.Services.AddTransient<DotMarc.DnsPush.DnsPushBatchRunner>();
builder.Services.AddHostedService<DotMarc.DnsPush.DnsPushBatchWorker>();
builder.Services.AddTransient<DotMarc.DnsPush.DnsProviderCheckService>();
builder.Services.AddTransient<DotMarc.Data.BulkDomainActionService>();

builder.Services.AddHttpClient<DotMarc.IpEnrichment.IIpInfoLookup, DotMarc.IpEnrichment.RdapIpInfoLookup>(client =>
{
    client.BaseAddress = new Uri("https://rdap.org/");
    client.DefaultRequestHeaders.Add("User-Agent", "dotMARC (+https://github.com/homotechsual/dotMARC)");
    // Only 4 lookups can run concurrently app-wide (DomainDetail.razor's EnrichmentThrottle
    // semaphore), so HttpClient's 100s default timeout would let one hung request block that
    // permit long enough to stall enrichment for every other visitor. 10s is generous for a
    // simple RDAP GET.
    client.Timeout = TimeSpan.FromSeconds(10);
});

if (demoOptions.Enabled)
{
    builder.Services.AddHostedService<DotMarc.Demo.DemoDataResetService>();
}
else
{
    // PollingService has two constructors (one for direct test construction, one for the real
    // DI-scoped host path), both with 3 parameters. The built-in container's own constructor
    // selection does NOT consult [ActivatorUtilitiesConstructor] when activating a plain
    // AddHostedService<PollingService>() registration, so that alone throws "ambiguous
    // constructors" here (both IGraphMailboxClient and DotMarcDbContext are also registered in
    // this container). Routing activation through ActivatorUtilities.CreateInstance explicitly
    // does honor that attribute, so it deterministically selects the host constructor.
    builder.Services.AddHostedService<PollingService>(sp => ActivatorUtilities.CreateInstance<PollingService>(sp));
}

if (demoOptions.Enabled)
{
    builder.Services.AddAuthentication(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            options.LoginPath = "/demo";
            options.AccessDeniedPath = "/AccessDenied";
            options.Events.OnRedirectToAccessDenied = DotMarc.Portal.ClientPortalRedirects.OnRedirectToAccessDenied;
        });
}
else
{
    builder.Services.AddAuthentication(Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApp(builder.Configuration.GetSection("EntraId"));

    // AddMicrosoftIdentityWebApp wires up cookie authentication under CookieAuthenticationDefaults's
    // standard "Cookies" scheme alongside OpenIdConnect. Its default AccessDeniedPath sends a denied
    // user to a generic ASP.NET Core 403 page; pointing it at our own AccessDenied.razor instead gives
    // them an explanation instead of a raw 404/403.
    builder.Services.Configure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(
        Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme,
        options =>
        {
            options.AccessDeniedPath = "/AccessDenied";
            // Client portal users are sent back to the portal rather than to the access denied page.
            options.Events.OnRedirectToAccessDenied = DotMarc.Portal.ClientPortalRedirects.OnRedirectToAccessDenied;
        });

    // Records each Entra sign-in once, as it completes, rather than in the claims transformation, which runs on
    // every request. Chains onto whatever handler Microsoft.Identity.Web has already set.
    builder.Services.Configure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
        Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectDefaults.AuthenticationScheme,
        options =>
        {
            var previousOnTokenValidated = options.Events.OnTokenValidated;
            options.Events.OnTokenValidated = async tokenValidatedContext =>
            {
                await previousOnTokenValidated(tokenValidatedContext);
                if (tokenValidatedContext.Principal is { } principal)
                {
                    var signInAuditor = tokenValidatedContext.HttpContext.RequestServices.GetRequiredService<DotMarc.Audit.SignInAuditor>();
                    await signInAuditor.RecordAsync(principal, tokenValidatedContext.HttpContext.RequestAborted);
                }
            };

            // A sign-in Entra sends back as failed, most often because the tenant hasn't approved dotMARC yet, goes to a
            // page that says why instead of the generic error page.
            var previousOnRemoteFailure = options.Events.OnRemoteFailure;
            options.Events.OnRemoteFailure = async remoteFailureContext =>
            {
                await previousOnRemoteFailure(remoteFailureContext);
                if (remoteFailureContext.Result is not null)
                {
                    return;
                }

                var failure = DotMarc.Security.SignInFailure.Classify(remoteFailureContext.Failure?.Message);
                remoteFailureContext.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>()
                    .LogWarning(remoteFailureContext.Failure, "Entra sign-in failed ({SignInFailureKind}, {SignInFailureCode})", failure.Kind, failure.Code);
                remoteFailureContext.Response.Redirect(failure.ProblemPagePath);
                remoteFailureContext.HandleResponse();
            };
        });
}

builder.Services.AddDotMarcApi(builder.Configuration);
builder.Services.AddDotMarcOpenApi();
builder.Services.AddScoped<Microsoft.AspNetCore.Authentication.IClaimsTransformation, DotMarc.Security.UserAccessClaimsTransformation>();
builder.Services.AddScoped<DotMarc.Audit.AuditActorAccessor>();
builder.Services.AddSingleton<DotMarc.Audit.AuditRecorder>();
builder.Services.AddSingleton<DotMarc.Audit.SignInAuditor>();

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireClaim(DotMarc.Security.UserAccessClaimsTransformation.PermissionClaimType)
        .Build();

    foreach (var permission in Enum.GetValues<Permission>())
    {
        options.AddPolicy(permission.ToString(), policy =>
            policy.RequireClaim(DotMarc.Security.UserAccessClaimsTransformation.PermissionClaimType, permission.ToString()));
    }

    options.AddPolicy("DomainsWrite", policy => policy.RequireClaim(
        DotMarc.Security.UserAccessClaimsTransformation.PermissionClaimType,
        nameof(Permission.DomainsAdd), nameof(Permission.DomainsEdit), nameof(Permission.DomainsReorder), nameof(Permission.DomainsDelete)));
    options.AddPolicy("DomainDnsSetup", policy => policy
        .RequireClaim(DotMarc.Security.UserAccessClaimsTransformation.PermissionClaimType, nameof(Permission.DomainsEdit))
        .RequireClaim(DotMarc.Security.UserAccessClaimsTransformation.PermissionClaimType, nameof(Permission.MtaStsManage)));

    options.AddPolicy("GroupsOrTagsWrite", policy => policy.RequireClaim(
        DotMarc.Security.UserAccessClaimsTransformation.PermissionClaimType,
        nameof(Permission.GroupsAdd), nameof(Permission.GroupsRename), nameof(Permission.GroupsDelete),
        nameof(Permission.TagsAdd), nameof(Permission.TagsEdit), nameof(Permission.TagsDelete)));

    options.AddPolicy("GroupsManage", policy => policy.RequireClaim(
        DotMarc.Security.UserAccessClaimsTransformation.PermissionClaimType,
        nameof(Permission.GroupsAdd), nameof(Permission.GroupsRename), nameof(Permission.GroupsDelete)));
    options.AddPolicy("TagsManage", policy => policy.RequireClaim(
        DotMarc.Security.UserAccessClaimsTransformation.PermissionClaimType,
        nameof(Permission.TagsAdd), nameof(Permission.TagsEdit), nameof(Permission.TagsDelete)));

    ApiPolicies.Add(options);

    // The client portal's own policy. ClientPortalGate fails every other policy for portal users.
    options.AddPolicy(DotMarc.Portal.ClientPortalGate.PolicyName, policy => policy.RequireAuthenticatedUser().AddRequirements(new DotMarc.Portal.ClientPortalRequirement()));
});
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, DotMarc.Portal.ClientPortalGate>();
builder.Services.AddScoped<DotMarc.Portal.PortalData>();
builder.Services.AddScoped<DotMarc.Portal.PortalBrandLoader>();
builder.Services.AddScoped<DotMarc.Portal.SponsorLinkState>();
builder.Services.AddScoped<DotMarc.Reporting.ClientReports.ClientReportBuilder>();
builder.Services.AddScoped<DotMarc.Reporting.ClientReports.ClientReportDispatcher>();
builder.Services.AddScoped<DotMarc.Reporting.ClientReports.ClientReportRunner>();
builder.Services.AddHostedService<DotMarc.Reporting.ClientReports.ClientReportScheduler>();

builder.Services.Configure<InitialAdminsOptions>(builder.Configuration.GetSection(InitialAdminsOptions.SectionName));

builder.Services.AddCascadingAuthenticationState();

if (demoOptions.Enabled)
{
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<IDnsPushProvider>(builder.Services);
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<IDnsProviderDetector>(builder.Services);
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<IDmarcTxtLookup>(builder.Services);
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<ITlsrptTxtLookup>(builder.Services);
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<DotMarc.MtaSts.IMtaStsCnameLookup>(builder.Services);
    builder.Services.AddSingleton<DotMarc.Demo.DemoDnsRecords>();
    Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<DotMarc.Dns.IObservedDnsRecordLookup>(builder.Services);
    builder.Services.AddHttpClient<DotMarc.Dns.IObservedDnsRecordLookup, DotMarc.Demo.DemoObservedDnsRecordLookup>(client =>
        client.BaseAddress = new Uri("https://cloudflare-dns.com/"));
    foreach (var key in new[] { "cloudflare", "azure-dns", "google-cloud-dns" })
        builder.Services.AddSingleton<IDnsPushProvider>(services => new DotMarc.Demo.DemoDnsPushProvider(key, services.GetRequiredService<DotMarc.Demo.DemoDnsRecords>()));
    builder.Services.AddSingleton<IDnsProviderDetector, DotMarc.Demo.DemoDnsProviderDetector>();
    builder.Services.AddSingleton<IDmarcTxtLookup, DotMarc.Demo.DemoDmarcTxtLookup>();
    builder.Services.AddSingleton<ITlsrptTxtLookup, DotMarc.Demo.DemoTlsrptTxtLookup>();
    builder.Services.AddSingleton<DotMarc.MtaSts.IMtaStsCnameLookup, DotMarc.Demo.DemoMtaStsCnameLookup>();
    builder.Services.Configure<GraphOptions>(options =>
    {
        options.MailboxAddress = "dmarc@demo.example";
        options.TlsrptMailboxAddress = "tlsrpt@demo.example";
    });
    builder.Services.Configure<DotMarc.MtaSts.MtaStsOptions>(options => { options.HostingHostname = "mta-sts.demo.example"; options.Provisioner = "Caddy"; });
}

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var context = scope.ServiceProvider.GetRequiredService<DotMarcDbContext>();
    await DatabaseMigrator.MigrateWithLeaderLockAsync(context);
    // AccessBootstrapper is a static class (matching this project's other *ManagementService
    // statics), so it can't take a constructor-injected ILogger<AccessBootstrapper> the way
    // PollingService does - a static class can't be used as a generic type argument. Creating a
    // logger from the category type directly gets the same category-name behavior ILogger<T>
    // would have given a non-static class.
    var accessBootstrapperLogger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AccessBootstrapper));
    await AccessBootstrapper.BootstrapWithLeaderLockAsync(context, scope.ServiceProvider.GetRequiredService<IOptions<InitialAdminsOptions>>(), accessBootstrapperLogger);

    if (demoOptions.Enabled)
    {
        // AccessBootstrapper (just above) already saved and tracks Admin/Viewer Role entities on
        // this same context. DemoDataSeeder.ResetAsync truncates every table with raw SQL - which
        // bypasses the change tracker entirely - then inserts its own fresh Role rows; Postgres
        // reissues identity 1 for those (RESTART IDENTITY), colliding with the still-tracked stale
        // Role from bootstrap. Clearing the tracker first (nothing above still needs saving; it's
        // all already persisted) avoids that collision.
        context.ChangeTracker.Clear();

        var nowUtc = DateTimeOffset.UtcNow;
        var dataset = DotMarc.Demo.DemoDataGenerator.Generate(new Random(DotMarc.Demo.DemoDataResetService.SeedFor(nowUtc)), nowUtc);
        await DotMarc.Demo.DemoDataSeeder.ResetAsync(context, dataset);
    }
}

// Must run first, before any other middleware that reads the request's scheme/host (redirects,
// authentication challenges, static files) - otherwise those still see the proxy's original
// (unforwarded) http request.
app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

// An error the API didn't expect is a problem+json 500, as its OpenAPI document says, not the UI's error page. Ahead of
// UseDotMarcBadRequests, so a request the API couldn't read stays the 400 that turns it into.
app.UseWhen(httpContext => httpContext.Request.Path.StartsWithSegments("/api"), api => api.UseExceptionHandler());

// FallbackPolicy below requires an authenticated user with a permission claim on every endpoint
// by default. Without AllowAnonymous, static assets inherit that policy too - the very first
// unauthenticated request (before anyone has signed in or picked a demo persona) gets its CSS/JS
// requests redirected by the auth challenge to the login/demo page, so the browser receives that
// page's HTML instead of the asset it asked for ("Unexpected token '<'" in the console).
app.MapStaticAssets().AllowAnonymous();

app.UseDotMarcBadRequests();

// Empty error responses from the API (a malformed JSON body, for one) become problem+json; the UI keeps its own pages.
app.UseWhen(httpContext => httpContext.Request.Path.StartsWithSegments("/api"), api => api.UseStatusCodePages());

app.UseAuthentication();
app.UseAuthorization();
// After authorization, so the API's limiter sees the key, not the browser's cookie user.
app.UseRateLimiter();
app.UseAntiforgery();

app.MapPost("/signout", async (HttpContext httpContext) =>
{
    await httpContext.SignOutAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme);

    if (!demoOptions.Enabled)
    {
        await httpContext.SignOutAsync(Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectDefaults.AuthenticationScheme);
    }

    return Results.Redirect("/");
}).RequireAuthorization();

if (demoOptions.Enabled)
{
    app.MapPost("/demo/sign-in/{persona}", async (string persona, HttpContext httpContext, DotMarc.Audit.SignInAuditor signInAuditor) =>
    {
        string email;
        string displayName;
        switch (persona)
        {
            case "admin":
                email = DotMarc.Demo.DemoDataSeeder.AdminEmail;
                displayName = "Demo Admin";
                break;
            case "viewer":
                email = DotMarc.Demo.DemoDataSeeder.ViewerEmail;
                displayName = $"Demo Viewer ({DotMarc.Demo.DemoDataSeeder.ViewerScopedGroupName})";
                break;
            case "client":
                email = DotMarc.Demo.DemoDataSeeder.ClientEmail;
                displayName = $"Demo Client ({DotMarc.Demo.DemoDataSeeder.ViewerScopedGroupName})";
                break;
            default:
                return Results.BadRequest($"Unknown demo persona '{persona}'.");
        }

        // No antiforgery token: the only effect of this endpoint is changing which fixed demo
        // persona the calling browser's own session views as - there's no cross-user or
        // cross-tenant side effect a forged request could cause, so skipping CSRF protection
        // here (unlike every other mutating endpoint in this app, which goes through Blazor's
        // own antiforgery-protected form handling) is a deliberate, low-risk simplification.
        var identity = new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim("preferred_username", email),
                new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, displayName)
            ],
            Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme,
            nameType: System.Security.Claims.ClaimTypes.Name,
            roleType: System.Security.Claims.ClaimTypes.Role);

        var principal = new System.Security.Claims.ClaimsPrincipal(identity);
        await httpContext.SignInAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme, principal);
        await signInAuditor.RecordAsync(principal, httpContext.RequestAborted);

        return Results.Redirect("/");
    }).AllowAnonymous();
}

// Both endpoints below are hostname-routed (mta-sts.<domain>), not path-routed under this app's
// own hostname, so they're unauthenticated by necessity - Caddy and receiving mail servers are
// never signed in. Gating is done by looking up the Domain instead (see each endpoint).

// Caddy's on-demand-TLS "ask" callback: only let Caddy attempt certificate issuance for a
// hostname once DNS has actually been verified to point here, not the moment a customer merely
// enables hosting (PendingDns) - otherwise a typo'd or not-yet-propagated CNAME would burn a
// Let's Encrypt validation attempt against a hostname that doesn't resolve here yet.
app.MapGet("/.well-known/mta-sts-ask", async (string domain, IDbContextFactory<DotMarcDbContext> dbContextFactory) =>
{
    const string prefix = "mta-sts.";
    if (!domain.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
    {
        return Results.NotFound();
    }

    await using var context = await dbContextFactory.CreateDbContextAsync();
    var domainName = domain[prefix.Length..];
    var isProvisionable = await context.Domains.AsNoTracking().AnyAsync(d =>
        d.Name == domainName &&
        d.MtaStsEnabled &&
        (d.MtaStsStatus == MtaStsStatus.PendingCertificate || d.MtaStsStatus == MtaStsStatus.Active || d.MtaStsStatus == MtaStsStatus.Failed));

    return isProvisionable ? Results.Ok() : Results.NotFound();
}).AllowAnonymous();

// The actual hosted policy, served on mta-sts.<domain> (matched by Host header, since this app
// has no other way to distinguish which of potentially many hosted domains a request is for).
app.MapGet("/.well-known/mta-sts.txt", async (HttpContext httpContext, IDbContextFactory<DotMarcDbContext> dbContextFactory) =>
{
    const string prefix = "mta-sts.";
    var host = httpContext.Request.Host.Host;
    if (!host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
    {
        return Results.NotFound();
    }

    await using var context = await dbContextFactory.CreateDbContextAsync();
    var domainName = host[prefix.Length..];
    var domain = await context.Domains.AsNoTracking().FirstOrDefaultAsync(d => d.Name == domainName);
    if (domain is null || !domain.MtaStsEnabled)
    {
        return Results.NotFound();
    }

    var policyText = MtaStsPolicyRenderer.Render(domain.MtaStsMode, domain.MtaStsMxHosts, domain.MtaStsMaxAgeSeconds);
    return Results.Text(policyText, "text/plain");
}).AllowAnonymous();

// Unlike the two /.well-known/mta-sts* endpoints above, these run under this app's own hostname
// and DO require the caller to already be signed in - a push is a write action gated by the same
// permission its target already needs (MtaStsManage for the CNAME, DomainsEdit for the DMARC TXT
// record), checked explicitly below since /start doesn't yet know which target it's for from route
// data alone.
// The Import domains page's sample files, built from the same rows so the CSV and Excel versions always match.
app.MapGet("/domains/import/sample.csv", () =>
        Results.File(System.Text.Encoding.UTF8.GetBytes(DotMarc.DomainImport.DomainImportSamples.Csv), "text/csv", "dotmarc-domain-import-sample.csv"))
    .RequireAuthorization(nameof(Permission.DomainsAdd));
app.MapGet("/domains/import/sample.xlsx", () =>
        Results.File(DotMarc.DomainImport.DomainImportSamples.Xlsx(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "dotmarc-domain-import-sample.xlsx"))
    .RequireAuthorization(nameof(Permission.DomainsAdd));
// Streams the rows the Audit log page's filters match. The filter travels in the query string, and the export is
// itself recorded, so who took a copy of the log is part of the log.
app.MapGet("/audit/export", async (HttpContext httpContext, IDbContextFactory<DotMarcDbContext> dbContextFactory, DotMarc.Audit.AuditRecorder auditRecorder) =>
{
    var filter = DotMarc.Audit.AuditFilter.FromQuery(httpContext.Request.Query);
    await auditRecorder.RecordAsync(DotMarc.Audit.AuditLog.Create(DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User),
        DotMarc.Audit.AuditEntryKind.Change, DotMarc.Audit.AuditActions.AuditExported, null, $"Exported the audit log ({filter.Describe()})"));

    httpContext.Response.ContentType = "text/csv; charset=utf-8";
    httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"dotmarc-audit-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.csv\"";

    await using var context = await dbContextFactory.CreateDbContextAsync(httpContext.RequestAborted);
    var entries = DotMarc.Audit.AuditQuery.Apply(context.AuditEntries.AsNoTracking(), filter)
        .OrderByDescending(entry => entry.OccurredUtc)
        .ThenByDescending(entry => entry.Id)
        .AsAsyncEnumerable();

    // A byte order mark so Excel reads the UTF-8 correctly.
    await using var writer = new StreamWriter(httpContext.Response.Body, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    await DotMarc.Audit.AuditCsv.WriteAsync(writer, entries, httpContext.RequestAborted);
}).RequireAuthorization(nameof(Permission.AuditView));

app.MapGet("/dns-discovery/{provider}/start", async (
    string provider, int domainId, string? pushId, HttpContext httpContext, IEnumerable<IDnsPushProvider> pushProviders,
    DnsPushStateProtector stateProtector, IAuthorizationService authorizationService, IDbContextFactory<DotMarcDbContext> dbContextFactory) =>
{
    if (!DnsPushStartGuard.IsFromThisSite(httpContext.Request) || !Guid.TryParse(pushId, out var requestId))
        return Results.BadRequest();
    if (DotMarc.Portal.ClientPortalGate.IsPortalUser(httpContext.User)
        || !(await authorizationService.AuthorizeAsync(httpContext.User, nameof(Permission.DomainsEdit))).Succeeded)
        return Results.Forbid();
    var owner = DotMarc.Reporting.DashboardPreferencesStore.UserKeyOf(DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User));
    if (owner is null) return Results.Forbid();
    await using var context = await dbContextFactory.CreateDbContextAsync(httpContext.RequestAborted);
    var scope = DotMarc.Portal.PortalData.ScopedGroupIds(httpContext.User);
    if (!await context.Domains.AnyAsync(domain => domain.Id == domainId
        && (scope.Count == 0 || domain.Groups.Any(group => scope.Contains(group.Id))), httpContext.RequestAborted))
        return Results.NotFound();
    var pushProvider = await pushProviders.FindConfiguredAsync(provider, httpContext.RequestAborted);
    if (pushProvider is not IDkimProviderDiscovery discovery) return Results.NotFound();
    var (verifier, challenge) = PkceGenerator.Generate();
    var protectedState = stateProtector.Protect(domainId, "dkim-discovery", verifier, DateTimeOffset.UtcNow,
        $"{provider}|{owner}", requestId.ToString());
    var redirectUri = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/dns-discovery/{provider}/callback";
    return Results.Redirect(await discovery.BuildDkimDiscoveryAuthorizationUrlAsync(protectedState, challenge, redirectUri, httpContext.RequestAborted));
});

app.MapGet("/dns-discovery/{provider}/callback", async (
    string provider, string? code, string? state, string? error, HttpContext httpContext, IEnumerable<IDnsPushProvider> pushProviders,
    DnsPushStateProtector stateProtector, IAuthorizationService authorizationService, IDbContextFactory<DotMarcDbContext> dbContextFactory,
    IDnsProviderDetector detector, ILogger<Program> logger, AppTitle appTitle) =>
{
    var decoded = state is null ? null : stateProtector.Unprotect(state, DateTimeOffset.UtcNow);
    IResult Fail(string message) => DkimDiscoveryPopupResult.Close(new([], false, message), decoded?.PushId, appTitle);
    var owner = DotMarc.Reporting.DashboardPreferencesStore.UserKeyOf(DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User));
    if (decoded is null || decoded.PushTarget != "dkim-discovery" || decoded.BatchId is not null || owner is null
        || decoded.Payload != $"{provider}|{owner}" || !Guid.TryParse(decoded.PushId, out _)
        || DotMarc.Portal.ClientPortalGate.IsPortalUser(httpContext.User)
        || !(await authorizationService.AuthorizeAsync(httpContext.User, nameof(Permission.DomainsEdit))).Succeeded)
        return Fail("Discovery expired or is no longer authorized. Start again from the domain.");
    await using var context = await dbContextFactory.CreateDbContextAsync(httpContext.RequestAborted);
    var scope = DotMarc.Portal.PortalData.ScopedGroupIds(httpContext.User);
    var domain = await context.Domains.AsNoTracking().Where(candidate => candidate.Id == decoded.DomainId
        && (scope.Count == 0 || candidate.Groups.Any(group => scope.Contains(group.Id))))
        .Select(candidate => candidate.Name).SingleOrDefaultAsync(httpContext.RequestAborted);
    if (domain is null) return Fail("The domain is no longer accessible.");
    if (error is not null || string.IsNullOrEmpty(code)) return Fail("DNS provider sign-in was cancelled or failed.");
    var pushProvider = await pushProviders.FindConfiguredAsync(provider, httpContext.RequestAborted);
    if (pushProvider is not IDkimProviderDiscovery discovery) return Fail("The DNS provider is not configured for discovery.");
    try
    {
        var detection = await detector.DetectAsync(domain, httpContext.RequestAborted);
        if (!string.Equals(detection.Provider.ToProviderKey(), provider, StringComparison.OrdinalIgnoreCase))
            return Fail("The domain's current DNS provider does not match the authorized provider.");
        var redirectUri = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/dns-discovery/{provider}/callback";
        var exchange = await pushProvider.ExchangeAsync(code, decoded.CodeVerifier, redirectUri, httpContext.RequestAborted);
        if (exchange.Session is not { } session) return Fail(exchange.Failure?.DetailMessage ?? "The DNS provider sign-in did not produce a session.");
        var result = await discovery.DiscoverDkimAsync(session, detection.ZoneName, domain, httpContext.RequestAborted);
        return DkimDiscoveryPopupResult.Close(result, decoded.PushId, appTitle);
    }
    catch (Exception exception) when (exception is HttpRequestException or System.Text.Json.JsonException)
    {
        logger.LogWarning(exception, "DKIM provider discovery failed for domain {DomainId}", decoded.DomainId);
        return Fail("DNS provider discovery failed. Existing selectors were not changed.");
    }
});

app.MapGet("/dns-push/{provider}/start", async (
    string provider, int domainId, string target, string? payload, string? pushId, HttpContext httpContext,
    IEnumerable<IDnsPushProvider> pushProviders, IEnumerable<IDnsChangeBuilder> changeBuilders, DnsPushStateProtector stateProtector, DnsPushReviewReceiptProtector reviewReceipts,
    IAuthorizationService authorizationService, IDbContextFactory<DotMarcDbContext> dbContextFactory) =>
{
    // Bound editor payloads before putting them in encrypted push state.
    var changeBuilder = changeBuilders.Find(target);
    if (changeBuilder is null || payload?.Length > 4000
        || target == "domain-setup" && (payload?.Length != 64 || !payload.All(char.IsAsciiHexDigit)))
    {
        return Results.BadRequest();
    }

    // Only from dotMARC's own pages: see DnsPushStartGuard for why a link from elsewhere mustn't start a push.
    if (!DnsPushStartGuard.IsFromThisSite(httpContext.Request))
    {
        return Results.BadRequest();
    }

    var authResult = await authorizationService.AuthorizeAsync(httpContext.User, changeBuilder.RequiredPolicy);
    if (!authResult.Succeeded)
    {
        return Results.Forbid();
    }
    if (target is "dmarc" or "dkim" && reviewReceipts.Unprotect(payload, domainId, target, provider,
        DotMarc.Reporting.DashboardPreferencesStore.UserKeyOf(DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User)), DateTimeOffset.UtcNow) is null)
        return Results.BadRequest();

    if (target is "domain-setup" or "dmarc" or "dkim")
    {
        await using var context = await dbContextFactory.CreateDbContextAsync(httpContext.RequestAborted);
        var scope = DotMarc.Portal.PortalData.ScopedGroupIds(httpContext.User);
        if (!await context.Domains.AnyAsync(domain => domain.Id == domainId
            && (scope.Count == 0 || domain.Groups.Any(group => scope.Contains(group.Id))), httpContext.RequestAborted))
            return Results.NotFound();
    }

    var pushProvider = await pushProviders.FindConfiguredAsync(provider);
    if (pushProvider is null)
    {
        return Results.NotFound();
    }

    var (codeVerifier, codeChallenge) = PkceGenerator.Generate();
    // The page's own id for this push, handed back with the result. Only a GUID is kept: it's echoed into the result page.
    var state = stateProtector.Protect(domainId, target, codeVerifier, DateTimeOffset.UtcNow, payload, Guid.TryParse(pushId, out var parsedPushId) ? parsedPushId.ToString() : null);
    var redirectUri = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/dns-push/{provider}/callback";

    return Results.Redirect(await pushProvider.BuildAuthorizationUrlAsync(state, codeChallenge, redirectUri));
});

// The same sign-in as /start, for a batch of domains reviewed beforehand (see DnsPushBatchService). Only the batch id travels in the state.
app.MapGet("/dns-push/{provider}/start-batch", async (
    string provider, Guid batchId, HttpContext httpContext,
    IEnumerable<IDnsPushProvider> pushProviders, IEnumerable<IDnsChangeBuilder> changeBuilders, DnsPushStateProtector stateProtector,
    IAuthorizationService authorizationService, IDbContextFactory<DotMarcDbContext> dbContextFactory) =>
{
    // Only from dotMARC's own pages: see DnsPushStartGuard for why a link from elsewhere mustn't start a push.
    if (!DnsPushStartGuard.IsFromThisSite(httpContext.Request))
    {
        return Results.BadRequest();
    }

    await using var context = await dbContextFactory.CreateDbContextAsync();
    var check = await DnsPushBatchGate.CheckAsync(
        context, batchId, DotMarc.Reporting.DashboardPreferencesStore.UserKeyOf(DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User)), provider, DateTimeOffset.UtcNow, CancellationToken.None);
    if (check.Problem is { } problem)
    {
        return problem switch
        {
            DnsPushBatchProblem.NotFound => Results.NotFound(),
            DnsPushBatchProblem.SomeoneElses => Results.Forbid(),
            _ => Results.BadRequest()
        };
    }

    var batch = check.Batch!;
    if (changeBuilders.Find(batch.Target) is not { } changeBuilder || !(await authorizationService.AuthorizeAsync(httpContext.User, changeBuilder.RequiredPolicy)).Succeeded)
    {
        return Results.Forbid();
    }
    if (!await DnsPushBatchAccess.InScopeAsync(context, httpContext.User, batch.Domains.Where(row => row.Included).Select(row => row.DomainId), httpContext.RequestAborted))
        return Results.Forbid();

    var pushProvider = await pushProviders.FindConfiguredAsync(provider);
    if (pushProvider is null)
    {
        return Results.NotFound();
    }

    var (codeVerifier, codeChallenge) = PkceGenerator.Generate();
    var state = stateProtector.Protect(0, batch.Target, codeVerifier, DateTimeOffset.UtcNow, pushId: batchId.ToString(), batchId: batchId);
    var redirectUri = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/dns-push/{provider}/callback";

    return Results.Redirect(await pushProvider.BuildAuthorizationUrlAsync(state, codeChallenge, redirectUri));
});

app.MapGet("/dns-push/{provider}/callback", async (
    string provider, string? code, string? state, string? error, HttpContext httpContext,
    IEnumerable<IDnsPushProvider> pushProviders, IEnumerable<IDnsChangeBuilder> changeBuilders, DnsPushStateProtector stateProtector, DnsPushReviewReceiptProtector reviewReceipts,
    IDbContextFactory<DotMarcDbContext> dbContextFactory, DnsPushPlanner planner, DnsPushBatchCallback batchCallback,
    IAuthorizationService authorizationService, DotMarc.Audit.AuditRecorder auditRecorder, ILogger<Program> logger, AppTitle appTitle) =>
{
    var pushProvider = await pushProviders.FindConfiguredAsync(provider);
    var decodedState = state is null ? null : stateProtector.Unprotect(state, DateTimeOffset.UtcNow);
    if (pushProvider is null || decodedState is null)
    {
        return DnsPushPopupResult.Close("invalid", appTitle, decodedState?.PushId);
    }

    // A batch of domains: the batch has its own checks and runs in the background. Anything without a batch id is a single-domain push, below.
    if (decodedState.BatchId is not null)
    {
        await using var batchContext = await dbContextFactory.CreateDbContextAsync();
        var batchRedirectUri = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/dns-push/{provider}/callback";
        var batchFlag = await batchCallback.HandleAsync(
            batchContext, pushProvider, decodedState, code, error, batchRedirectUri, httpContext.User, DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User), CancellationToken.None);
        return DnsPushPopupResult.Close(batchFlag, appTitle, decodedState.PushId);
    }

    // The signed state proves the /start redirect was legitimate, but says nothing about whether
    // whoever's browser lands HERE still holds the permission the push actually needs - re-run the
    // same target-to-policy check /start already made rather than relying solely on the app's
    // FallbackPolicy (any authenticated user).
    var changeBuilder = changeBuilders.Find(decodedState.PushTarget);
    if (changeBuilder is null)
    {
        return DnsPushPopupResult.Close("invalid", appTitle, decodedState?.PushId);
    }
    if (decodedState.PushTarget == "domain-setup" && decodedState.Payload is null)
    {
        return DnsPushPopupResult.Close("invalid", appTitle, decodedState.PushId);
    }
    var authResult = await authorizationService.AuthorizeAsync(httpContext.User, changeBuilder.RequiredPolicy);
    if (!authResult.Succeeded)
    {
        return DnsPushPopupResult.Close("invalid", appTitle, decodedState?.PushId);
    }

    await using var context = await dbContextFactory.CreateDbContextAsync();
    var domain = await context.Domains.AsNoTracking().Include(d => d.DkimRecords).WithBaselineExpectations().AsSplitQuery()
        .SingleOrDefaultAsync(d => d.Id == decodedState.DomainId);
    if (domain is null)
    {
        return DnsPushPopupResult.Close("invalid", appTitle, decodedState?.PushId);
    }
    DnsPushReviewReceipt? receipt = null;
    if (decodedState.PushTarget is "dmarc" or "dkim")
    {
        receipt = reviewReceipts.Unprotect(decodedState.Payload, domain.Id, decodedState.PushTarget, provider,
            DotMarc.Reporting.DashboardPreferencesStore.UserKeyOf(DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User)), DateTimeOffset.UtcNow);
        if (receipt is null) return DnsPushPopupResult.Close("invalid", appTitle, decodedState.PushId);
    }
    if (decodedState.PushTarget is "domain-setup" or "dmarc" or "dkim")
    {
        var scope = DotMarc.Portal.PortalData.ScopedGroupIds(httpContext.User);
        if (scope.Count > 0 && !await context.Domains.AnyAsync(candidate => candidate.Id == domain.Id
            && candidate.Groups.Any(group => scope.Contains(group.Id))))
            return DnsPushPopupResult.Close("invalid", appTitle, decodedState.PushId);
    }
    if (receipt?.IntentSnapshot is { } reviewedIntent)
    {
        var currentIntent = decodedState.PushTarget == "dkim"
            ? DotMarc.Baselines.ManagedDkimIntent.Snapshot(domain)
            : DotMarc.Baselines.ManagedDmarcIntent.Snapshot(domain, await context.DnsRecordSettings.AsNoTracking().SingleAsync());
        if (reviewedIntent != currentIntent)
            return DnsPushPopupResult.Close("review-changed", appTitle, decodedState.PushId);
    }

    if (error is not null || code is null)
    {
        return DnsPushPopupResult.Close("cancelled", appTitle, decodedState.PushId);
    }

    // The zone is found again now, and the plan built now, by the same planner a batch uses: see DnsPushPlanner for why (a domain whose DNS
    // moved provider since the page loaded is zone not found, never pushed to the wrong provider).
    var planning = await planner.PlanAsync(domain, changeBuilder, provider, receipt is null ? decodedState.Payload : null, CancellationToken.None,
        receipt?.PreserveDmarcDestinations ?? false);
    if (planning.Flag is not null)
    {
        return DnsPushPopupResult.Close(receipt is not null && planning.Flag == "nothing-to-push" ? "review-changed" : planning.Flag, appTitle, decodedState.PushId);
    }

    var changes = planning.Plan!.Changes;
    if (receipt is not null && receipt.Fingerprint != DnsPlanFingerprint.Of(changes))
        return DnsPushPopupResult.Close("review-changed", appTitle, decodedState.PushId);

    var redirectUri = $"{httpContext.Request.Scheme}://{httpContext.Request.Host}/dns-push/{provider}/callback";
    var result = await pushProvider.ExchangeAndPushAsync(code, decodedState.CodeVerifier, redirectUri, changes, CancellationToken.None);

    // A failed push can still have changed the zone (see DnsPushAudit), so every outcome that reached it is recorded.
    // The records are live in DNS by now, so this can't share a transaction with the change; it's best-effort.
    if (DotMarc.Audit.DnsPushAudit.CreateEntry(DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User), domain, provider, changes, result.Outcome) is { } pushEntry)
    {
        await auditRecorder.RecordAsync(pushEntry);
    }

    var resultFlag = DnsPushPopupResult.FlagFor(result.Outcome);
    if (decodedState.PushTarget == "domain-setup" && result.Outcome != DnsPushOutcome.Pushed)
        resultFlag = "setup-failed";

    // The popup's postMessage carries only this coarse flag - DetailMessage never reaches the
    // browser - so this is the only place the specific reason (status codes, provider error text)
    // survives at all. Logged at Warning for every non-Pushed outcome, not just
    // ReplaceFailedAfterDelete, since any of them can otherwise be silently undiagnosable.
    if (result.Outcome != DnsPushOutcome.Pushed)
    {
        logger.LogWarning("DNS push for domain {DomainId}, target {PushTarget} did not succeed: outcome={Outcome}, detail={DetailMessage}",
            decodedState.DomainId, decodedState.PushTarget, result.Outcome, result.DetailMessage);
    }

    return DnsPushPopupResult.Close(resultFlag, appTitle, decodedState.PushId);
});

// Connecting NinjaOne: an admin starts here from the NinjaOne tab, signs in at NinjaOne, and comes back to the
// callback. Only from dotMARC's own pages, for the same reason as DNS push (see DnsPushStartGuard).
app.MapGet("/psa/ninjaone/connect", async (HttpContext httpContext, DotMarc.Psa.NinjaOne.NinjaOneConnector connector, DotMarc.Psa.NinjaOne.NinjaOneStateProtector stateProtector, TimeProvider timeProvider) =>
{
    if (!DnsPushStartGuard.IsFromThisSite(httpContext.Request))
    {
        return Results.BadRequest();
    }

    var actor = DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User);
    var state = stateProtector.Protect(DotMarc.Psa.NinjaOne.NinjaOneStateProtector.UserKey(actor), timeProvider.GetUtcNow());
    var url = await connector.BuildAuthorizationUrlAsync(DotMarc.Psa.NinjaOne.NinjaOneConnector.RedirectUri(httpContext.Request), state, httpContext.RequestAborted);
    return Results.Redirect(url ?? "/alerts/psa?psa=ninjaone&ninjaone=not-configured");
}).RequireAuthorization(nameof(Permission.AlertsManage));

app.MapGet(DotMarc.Psa.NinjaOne.NinjaOneConnector.CallbackPath, async (string? code, string? state, string? error, HttpContext httpContext, DotMarc.Psa.NinjaOne.NinjaOneConnector connector) =>
{
    var outcome = await connector.CompleteAsync(DotMarc.Audit.AuditActor.FromPrincipal(httpContext.User), state, code, error,
        DotMarc.Psa.NinjaOne.NinjaOneConnector.RedirectUri(httpContext.Request), httpContext.RequestAborted);
    return Results.Redirect($"/alerts/psa?psa=ninjaone&ninjaone={DotMarc.Psa.NinjaOne.NinjaOneConnector.OutcomeKey(outcome)}");
}).RequireAuthorization(nameof(Permission.AlertsManage));

// Unauthenticated by necessity - HaloPSA's own outbound webhook config isn't confirmed to support
// custom headers, so the shared secret travels in the path instead. A non-matching secret returns
// 404 rather than 401 so an unauthenticated caller can't even confirm this endpoint exists.
//
// Binds the raw HttpRequest rather than a typed HaloWebhookTicketPayload parameter - a typed body
// parameter is parsed by ASP.NET Core's model binder before the handler runs at all, which would
// 400 a malformed body regardless of whether the secret is even right. The secret check has to
// happen first, and body parsing happens only after it passes, inside the handler.
app.MapPost("/integrations/halopsa/webhook/{secret}", async (
    string secret, HttpRequest request, IDbContextFactory<DotMarcDbContext> dbContextFactory, HaloWebhookActivity webhookActivity, IHaloPsaClient haloClient, IPsaTicketService ticketService, ILogger<Program> logger) =>
{
    await using var context = await dbContextFactory.CreateDbContextAsync();
    var settings = await context.HaloPsaSettings.SingleAsync();

    if (string.IsNullOrEmpty(settings.WebhookSecret) ||
        !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(settings.WebhookSecret)))
    {
        webhookActivity.Record(HaloWebhookDelivery.WrongSecret);
        return Results.NotFound();
    }

    HaloWebhookReading reading;
    try
    {
        using var document = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
        reading = HaloWebhookPayloadReader.Read(document.RootElement);
    }
    catch (JsonException ex)
    {
        // Nothing a retry from Halo would fix - log it and 200 rather than surfacing a failure
        // status that could trigger a retry storm.
        logger.LogWarning(ex, "Received an unparseable HaloPSA webhook payload.");
        webhookActivity.Record(HaloWebhookDelivery.Unreadable, detail: "The body wasn't JSON.");
        return Results.Ok();
    }

    if (reading.TicketId is not { } ticketNumber)
    {
        // Field names only: the values are ticket content, which doesn't belong in a log.
        logger.LogWarning("A HaloPSA webhook body had no ticket id dotMARC could find. Halo sent these fields: {Shape}", reading.Shape);
        webhookActivity.Record(HaloWebhookDelivery.Unreadable, detail: $"Halo sent: {reading.Shape}");
        return Results.Ok();
    }

    var statusId = reading.StatusId;
    if (statusId is null)
    {
        // An "event only" payload names the ticket but not its status, so ask Halo for it.
        try
        {
            statusId = await haloClient.GetTicketStatusAsync(settings, ticketNumber, request.HttpContext.RequestAborted);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or InvalidOperationException)
        {
            logger.LogWarning(ex, "A HaloPSA webhook named ticket {TicketId} but no status, and looking the status up failed.", ticketNumber);
            webhookActivity.Record(HaloWebhookDelivery.StatusUnknown, ticketNumber, detail: ex.Message);
            return Results.Ok();
        }
    }

    var payload = new HaloWebhookTicketPayload(ticketNumber, statusId.Value);

    if (!HaloWebhookStatusMatcher.IsClosedStatus(payload, settings))
    {
        webhookActivity.Record(HaloWebhookDelivery.OtherStatus, payload.TicketId, payload.StatusId);
        return Results.Ok();
    }

    // Resolves the alert (accepting a policy or nameserver change, as Acknowledge does) and closes its other PSA tickets.
    var resolvedAnAlert = await DotMarc.Psa.PsaTicketClosure.ResolveFromTicketAsync(
        context, ticketService, DotMarc.Psa.PsaKind.HaloPsa, payload.TicketId.ToString(System.Globalization.CultureInfo.InvariantCulture), request.HttpContext.RequestAborted);
    await context.SaveChangesAsync();

    webhookActivity.Record(HaloWebhookDelivery.ClosedStatus, payload.TicketId, payload.StatusId, resolvedAnAlert: resolvedAnAlert);
    return Results.Ok();
}).AllowAnonymous();

// A report as a PDF download, for the Reports dialog. Staff limited to some Groups can only download theirs.
app.MapGet("/reports/groups/{groupId:int}/pdf", async (int groupId, string? start, string? end, HttpContext httpContext,
    DotMarc.Reporting.ClientReports.ClientReportRunner runner, TimeProvider timeProvider, CancellationToken cancellationToken) =>
{
    if (!DotMarc.Reporting.ClientReports.ClientReportAccess.MayManage(httpContext.User, groupId))
    {
        return Results.Forbid();
    }

    if (!DateOnly.TryParseExact(start, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var startDay)
        || !DateOnly.TryParseExact(end, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var endDay))
    {
        return Results.BadRequest("start and end must be dates such as 2026-03-01.");
    }

    DotMarc.Reporting.ClientReports.ReportPeriod period;
    try
    {
        period = DotMarc.Reporting.ClientReports.ReportPeriods.FromRange(startDay, endDay, await runner.ZoneAsync(cancellationToken), timeProvider.GetUtcNow());
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(exception.Message.Split(" (Parameter")[0]);
    }

    var rendered = await runner.RenderAsync(groupId, period, cancellationToken);
    return rendered is { } file ? Results.File(file.Pdf, "application/pdf", file.FileName) : Results.NotFound();
}).RequireAuthorization(nameof(Permission.ReportsManage));

// Logos are shown to clients, on sign-in pages and in emails, so they're served without sign-in. Each upload gets a new
// unguessable id, so the response can be cached for good.
app.MapGet("/branding/logo/{id:guid}", async (Guid id, HttpContext httpContext, IDbContextFactory<DotMarcDbContext> dbContextFactory) =>
{
    await using var context = await dbContextFactory.CreateDbContextAsync();
    var image = await context.BrandingImages.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.Id == id);
    if (image is null)
    {
        return Results.NotFound();
    }

    var headers = httpContext.Response.Headers;
    headers.CacheControl = "public, max-age=31536000, immutable";
    headers.ETag = $"\"{image.Sha256}\"";
    headers.XContentTypeOptions = "nosniff";
    if (image.ContentType == "image/svg+xml")
    {
        // Opened directly, an SVG is a document; this keeps it from running or fetching anything even so.
        headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'";
    }

    return Results.File(image.Bytes, image.ContentType);
}).AllowAnonymous();

app.MapDotMarcApi();
app.MapDotMarcOpenApi();

app.MapRazorComponents<DotMarc.Components.App>()
    .AddInteractiveServerRenderMode();

app.Run();
