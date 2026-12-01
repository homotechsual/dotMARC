using DotMarc.Data;
using DotMarc.Notifications;
using DotMarc.Psa;
using DotMarc.Tests.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace DotMarc.Tests.Psa;

/// <summary>Halo client IDs on Groups and Domains, and Halo ticket IDs on alerts, move into the shared PSA tables
/// on upgrade, so an install keeps raising and closing Halo tickets exactly as before.</summary>
[Collection("Postgres")]
public sealed class PsaDataMigrationTests(PostgresContainerFixture fixture)
{
    private const string MigrationBeforePsaTables = "20261006110411_AddAlertChannelSwitches";

    private static DotMarcDbContext CreateContext(string connectionString) =>
        new(new DbContextOptionsBuilder<DotMarcDbContext>().UseNpgsql(connectionString).Options);

    [Fact]
    public async Task HaloClientIdsAndTickets_AreCopiedIntoTheSharedTables()
    {
        var (connectionString, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            int groupId, domainId, openAlertId, resolvedAlertId;
            await using (var context = CreateContext(connectionString))
            {
                await context.GetService<IMigrator>().MigrateAsync(MigrationBeforePsaTables);

                await context.Database.ExecuteSqlRawAsync("""
                    INSERT INTO "Groups" ("Name", "HaloClientId") VALUES ('Client A', 7);
                    INSERT INTO "Domains" (
                        "Name", "HaloClientId", "IsMonitored", "SortOrder", "FirstSeenUtc", "DmarcCheckStatus",
                        "DkimCheckStatus", "DkimSelectors", "DmarcAuthorizationCheckStatus", "DnsProvider", "DnsNameservers",
                        "MtaStsEnabled", "MtaStsMaxAgeSeconds", "MtaStsMode", "MtaStsMxHosts", "MtaStsStatus",
                        "MxCheckStatus", "SpfCheckStatus", "TlsrptCheckStatus")
                    VALUES (
                        'contoso.io', 9, false, 0, NOW(), 'NotChecked',
                        'NotConfigured', ARRAY[]::text[], 'NotChecked', 'NotChecked', ARRAY[]::text[],
                        false, 604800, 'Testing', ARRAY[]::text[], 'NotConfigured',
                        'NotChecked', 'NotChecked', 'NotChecked');
                    INSERT INTO "AlertEvents" (
                        "DomainName", "AlertType", "Severity", "Title", "Message", "IsResolved", "CreatedUtc",
                        "ExternalTicketProvider", "ExternalTicketId")
                    VALUES
                        ('contoso.io', 'MissedReport', 'Warning', 'open', 'm', false, NOW(), 'HaloPSA', '100'),
                        ('contoso.io', 'MissedReport', 'Warning', 'resolved', 'm', true, NOW(), 'HaloPSA', '101'),
                        ('contoso.io', 'SpfMissing', 'Warning', 'none', 'm', false, NOW(), NULL, NULL);
                    """);
                groupId = await context.Database.SqlQueryRaw<int>("SELECT \"Id\" AS \"Value\" FROM \"Groups\" WHERE \"Name\" = 'Client A'").SingleAsync();
                domainId = await context.Database.SqlQueryRaw<int>("SELECT \"Id\" AS \"Value\" FROM \"Domains\" WHERE \"Name\" = 'contoso.io'").SingleAsync();
                openAlertId = await context.Database.SqlQueryRaw<int>("SELECT \"Id\" AS \"Value\" FROM \"AlertEvents\" WHERE \"Title\" = 'open'").SingleAsync();
                resolvedAlertId = await context.Database.SqlQueryRaw<int>("SELECT \"Id\" AS \"Value\" FROM \"AlertEvents\" WHERE \"Title\" = 'resolved'").SingleAsync();
                await context.Database.MigrateAsync();
            }

            await using var verify = CreateContext(connectionString);
            var links = await verify.PsaCompanyLinks.OrderBy(link => link.CompanyId).ToListAsync();
            Assert.Collection(links,
                groupLink => Assert.Equal((PsaKind.HaloPsa, (int?)groupId, (int?)null, "7", "7"), (groupLink.Psa, groupLink.GroupId, groupLink.DomainId, groupLink.CompanyId, groupLink.CompanyName)),
                domainLink => Assert.Equal((PsaKind.HaloPsa, (int?)null, (int?)domainId, "9", "9"), (domainLink.Psa, domainLink.GroupId, domainLink.DomainId, domainLink.CompanyId, domainLink.CompanyName)));

            var tickets = await verify.AlertTickets.OrderBy(ticket => ticket.TicketId).ToListAsync();
            Assert.Collection(tickets,
                openTicket => Assert.Equal((openAlertId, PsaKind.HaloPsa, "100", true), (openTicket.AlertEventId, openTicket.Psa, openTicket.TicketId, openTicket.IsOpen)),
                closedTicket => Assert.Equal((resolvedAlertId, PsaKind.HaloPsa, "101", false), (closedTicket.AlertEventId, closedTicket.Psa, closedTicket.TicketId, closedTicket.IsOpen)));
        }
    }

    [Fact]
    public async Task RollingBack_PutsHalosLinksAndTicketsBackOnTheOldColumns()
    {
        var (connectionString, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using var context = CreateContext(connectionString);
            await context.Database.MigrateAsync();
            var group = new Group { Name = "Client A", PsaCompanyLinks = [new PsaCompanyLink { Psa = PsaKind.HaloPsa, CompanyId = "7", CompanyName = "Contoso" }, new PsaCompanyLink { Psa = PsaKind.ConnectWise, CompanyId = "250", CompanyName = "Contoso Ltd" }] };
            var alert = new AlertEvent
            {
                DomainName = "contoso.io", AlertType = "MissedReport", Severity = "Warning", Title = "t", Message = "m",
                Tickets = [new AlertTicket { Psa = PsaKind.HaloPsa, TicketId = "100", IsOpen = true }],
            };
            context.AddRange(group, alert);
            await context.SaveChangesAsync();

            await context.GetService<IMigrator>().MigrateAsync("20261006145346_AddPsaCompanyLinksAndAlertTickets");

            var haloClientId = await context.Database.SqlQueryRaw<int?>("SELECT \"HaloClientId\" AS \"Value\" FROM \"Groups\" WHERE \"Id\" = {0}", group.Id).SingleAsync();
            var ticketId = await context.Database.SqlQueryRaw<string>("SELECT \"ExternalTicketId\" AS \"Value\" FROM \"AlertEvents\" WHERE \"Id\" = {0}", alert.Id).SingleAsync();
            Assert.Equal((7, "100"), (haloClientId, ticketId));
        }
    }

    [Fact]
    public async Task ALinkMustBelongToExactlyOneGroupOrDomain()
    {
        var (connectionString, cleanup) = await fixture.CreateDatabaseAsync();
        await using (cleanup)
        {
            await using var context = CreateContext(connectionString);
            await context.Database.MigrateAsync();
            context.PsaCompanyLinks.Add(new PsaCompanyLink { Psa = PsaKind.ConnectWise, CompanyId = "1", CompanyName = "Orphan" });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }
    }
}
