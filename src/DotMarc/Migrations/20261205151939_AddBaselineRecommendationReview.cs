using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddBaselineRecommendationReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "NeedsRecommendationReview",
                table: "DomainBaselines",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.Sql("""
                UPDATE "DomainBaselines" SET "NeedsRecommendationReview" = TRUE
                WHERE ("SystemIntentProfile" IN ('Active', 'Alias') AND "RequireDmarcReporting" IS DISTINCT FROM TRUE)
                   OR ("SystemIntentProfile" = 'Parked' AND
                       ("SendingProhibited" IS DISTINCT FROM TRUE OR "ReceivingProhibited" IS DISTINCT FROM TRUE
                        OR "RequireDmarcReporting" IS DISTINCT FROM TRUE OR "ExpectRegularReports" IS DISTINCT FROM FALSE
                        OR "TargetDmarcPolicy" IS DISTINCT FROM 'Reject'
                        OR ("TargetDmarcSubdomainPolicy" IS NOT NULL AND "TargetDmarcSubdomainPolicy" <> 'Reject')));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'Cannot downgrade baseline recommendation review; restore a pre-upgrade backup instead.'; END $$;");
        }
    }
}
