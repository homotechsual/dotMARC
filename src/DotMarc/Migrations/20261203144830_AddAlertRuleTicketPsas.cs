using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddAlertRuleTicketPsas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TicketPsaMode",
                table: "AlertRules",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "All");

            migrationBuilder.CreateTable(
                name: "AlertRulePsas",
                columns: table => new
                {
                    AlertRuleId = table.Column<int>(type: "integer", nullable: false),
                    Psa = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlertRulePsas", x => new { x.AlertRuleId, x.Psa });
                    table.ForeignKey(
                        name: "FK_AlertRulePsas_AlertRules_AlertRuleId",
                        column: x => x.AlertRuleId,
                        principalTable: "AlertRules",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AlertRulePsas");

            migrationBuilder.DropColumn(
                name: "TicketPsaMode",
                table: "AlertRules");
        }
    }
}
