using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddDomainBaselineDefinitions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DomainBaselines",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    SendingProhibited = table.Column<bool>(type: "boolean", nullable: true),
                    ReceivingProhibited = table.Column<bool>(type: "boolean", nullable: true),
                    RequireDmarcReporting = table.Column<bool>(type: "boolean", nullable: true),
                    ExpectRegularReports = table.Column<bool>(type: "boolean", nullable: true),
                    TargetDmarcPolicy = table.Column<string>(type: "text", nullable: true),
                    TargetDmarcSubdomainPolicy = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DomainBaselines", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DomainBaselines_Name",
                table: "DomainBaselines",
                column: "Name",
                unique: true);

            migrationBuilder.Sql("""
                INSERT INTO "DomainBaselines" ("Name", "ExpectRegularReports")
                VALUES ('Active', TRUE), ('Parked', FALSE), ('Alias', FALSE);
                UPDATE "DomainBaselines"
                SET "RequireDmarcReporting" = TRUE
                WHERE NOT EXISTS (SELECT 1 FROM "Domains")
                    AND NOT EXISTS (SELECT 1 FROM "Groups");
                UPDATE "DomainBaselines"
                SET "SendingProhibited" = TRUE, "ReceivingProhibited" = TRUE,
                    "RequireDmarcReporting" = TRUE, "TargetDmarcPolicy" = 'Reject'
                WHERE "Name" = 'Parked'
                    AND NOT EXISTS (SELECT 1 FROM "Domains")
                    AND NOT EXISTS (SELECT 1 FROM "Groups");
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'Cannot downgrade domain baselines; restore a pre-upgrade backup instead.'; END $$;");
        }
    }
}
