using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AssignDomainBaselineDefinitions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DomainBaselineId",
                table: "Groups",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DomainBaselineId",
                table: "Domains",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReceivingProhibitedOverride",
                table: "Domains",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequireDmarcReportingOverride",
                table: "Domains",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SendingProhibitedOverride",
                table: "Domains",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SystemIntentProfile",
                table: "DomainBaselines",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Groups_DomainBaselineId",
                table: "Groups",
                column: "DomainBaselineId");

            migrationBuilder.CreateIndex(
                name: "IX_Domains_DomainBaselineId",
                table: "Domains",
                column: "DomainBaselineId");

            migrationBuilder.CreateIndex(
                name: "IX_DomainBaselines_SystemIntentProfile",
                table: "DomainBaselines",
                column: "SystemIntentProfile",
                unique: true,
                filter: "\"SystemIntentProfile\" IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_Domains_DomainBaselines_DomainBaselineId",
                table: "Domains",
                column: "DomainBaselineId",
                principalTable: "DomainBaselines",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_Groups_DomainBaselines_DomainBaselineId",
                table: "Groups",
                column: "DomainBaselineId",
                principalTable: "DomainBaselines",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql("""
                UPDATE "DomainBaselines" SET "SystemIntentProfile" = "Name"
                    WHERE "Name" IN ('Active', 'Parked', 'Alias');
                UPDATE "Domains" d SET "DomainBaselineId" = b."Id"
                    FROM "DomainBaselines" b WHERE b."SystemIntentProfile" = d."IntentProfile";
                UPDATE "Groups" g SET "DomainBaselineId" = b."Id"
                    FROM "DomainBaselines" b WHERE b."SystemIntentProfile" = g."IntentProfile";
                UPDATE "Domains" SET
                    "SendingProhibitedOverride" = CASE WHEN "SendingProhibited" THEN TRUE ELSE NULL END,
                    "ReceivingProhibitedOverride" = CASE WHEN "ReceivingProhibited" THEN TRUE ELSE NULL END,
                    "RequireDmarcReportingOverride" = CASE WHEN NOT "RequireDmarcReporting" THEN FALSE ELSE NULL END;

                CREATE OR REPLACE VIEW "DomainTag" AS
                    SELECT "DomainsId", "TagsId" FROM "DomainTagManual"
                    UNION ALL
                    SELECT d."Id", t."Id"
                    FROM "Domains" d
                    LEFT JOIN LATERAL (
                        SELECT min(g."IntentProfile") AS profile
                        FROM "DomainGroup" dg JOIN "Groups" g ON g."Id" = dg."GroupsId"
                        WHERE dg."DomainsId" = d."Id" AND (g."IntentProfile" IS NOT NULL OR g."DomainBaselineId" IS NOT NULL)
                        HAVING count(DISTINCT g."IntentProfile") = 1
                            AND count(*) FILTER (WHERE g."DomainBaselineId" IS NOT NULL AND g."IntentProfile" IS NULL) = 0
                    ) inherited ON true
                    JOIN "Tags" t ON t."SystemIntentProfile" =
                        CASE WHEN d."DomainBaselineId" IS NOT NULL THEN d."IntentProfile"
                             ELSE COALESCE(d."IntentProfile", inherited.profile) END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'Cannot downgrade domain baseline assignments; restore a pre-upgrade backup instead.'; END $$;");
        }
    }
}
