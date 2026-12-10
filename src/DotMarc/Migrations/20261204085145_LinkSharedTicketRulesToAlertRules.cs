using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class LinkSharedTicketRulesToAlertRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AlertRuleId",
                table: "AlertTicketRules",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AlertTicketRules_AlertRuleId",
                table: "AlertTicketRules",
                column: "AlertRuleId");

            migrationBuilder.CreateIndex(
                name: "IX_AlertRules_Id_DefaultKey",
                table: "AlertRules",
                columns: new[] { "Id", "DefaultKey" },
                unique: true);

            migrationBuilder.Sql("""
                UPDATE "AlertTicketRules" AS ticket
                SET "AlertRuleId" = rule."Id"
                FROM "AlertRules" AS rule
                WHERE ticket."AlertType" = rule."DefaultKey";

                ALTER TABLE "AlertTicketRules"
                ADD CONSTRAINT "FK_AlertTicketRules_AlertRules_RuleType"
                FOREIGN KEY ("AlertRuleId", "AlertType")
                REFERENCES "AlertRules" ("Id", "DefaultKey")
                ON DELETE RESTRICT;
                """);

            migrationBuilder.AddForeignKey(
                name: "FK_AlertTicketRules_AlertRules_AlertRuleId",
                table: "AlertTicketRules",
                column: "AlertRuleId",
                principalTable: "AlertRules",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE "AlertTicketRules"
                DROP CONSTRAINT "FK_AlertTicketRules_AlertRules_RuleType";
                """);
            migrationBuilder.DropForeignKey(
                name: "FK_AlertTicketRules_AlertRules_AlertRuleId",
                table: "AlertTicketRules");

            migrationBuilder.DropIndex(
                name: "IX_AlertTicketRules_AlertRuleId",
                table: "AlertTicketRules");

            migrationBuilder.DropIndex(
                name: "IX_AlertRules_Id_DefaultKey",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "AlertRuleId",
                table: "AlertTicketRules");

        }
    }
}
