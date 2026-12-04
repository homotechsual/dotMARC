using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduledTicketDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TicketDelayMinutes",
                table: "AlertRules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TicketTrigger",
                table: "AlertRules",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Immediate");

            migrationBuilder.CreateTable(
                name: "AlertTicketDeliveries",
                columns: table => new
                {
                    AlertEventId = table.Column<int>(type: "integer", nullable: false),
                    Trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    DueUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    State = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Failure = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AlertTicketDeliveries", x => x.AlertEventId);
                    table.ForeignKey(
                        name: "FK_AlertTicketDeliveries_AlertEvents_AlertEventId",
                        column: x => x.AlertEventId,
                        principalTable: "AlertEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AlertTicketDeliveries_State",
                table: "AlertTicketDeliveries",
                column: "State");

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AlertTicketDeliveries");

            migrationBuilder.DropColumn(
                name: "TicketDelayMinutes",
                table: "AlertRules");

            migrationBuilder.DropColumn(
                name: "TicketTrigger",
                table: "AlertRules");
        }
    }
}
