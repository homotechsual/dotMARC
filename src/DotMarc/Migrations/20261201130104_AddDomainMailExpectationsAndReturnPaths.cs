using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddDomainMailExpectationsAndReturnPaths : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ReceivingProhibited",
                table: "Domains",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RequireDmarcReporting",
                table: "Domains",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<bool>(
                name: "SendingProhibited",
                table: "Domains",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ReturnPathSpfChecks",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    DomainId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "text", nullable: false),
                    CheckedUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    Detail = table.Column<string>(type: "text", nullable: true),
                    Error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReturnPathSpfChecks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReturnPathSpfChecks_Domains_DomainId",
                        column: x => x.DomainId,
                        principalTable: "Domains",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReturnPathSpfChecks_DomainId_Name",
                table: "ReturnPathSpfChecks",
                columns: new[] { "DomainId", "Name" },
                unique: true);

            migrationBuilder.Sql("""
                UPDATE "Domains"
                SET "DkimCheckStatus" = 'NotConfigured', "DkimCheckedUtc" = NULL, "DkimCheckDetail" = NULL,
                    "DmarcCheckStatus" = 'NotChecked', "DmarcCheckedUtc" = NULL, "DmarcCheckDetail" = NULL,
                    "DmarcAuthorizationCheckStatus" = 'NotChecked', "DmarcAuthorizationCheckedUtc" = NULL,
                    "DmarcAuthorizationCheckDetail" = NULL
                WHERE "SpfCheckStatus" = 'NullSpf';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReturnPathSpfChecks");

            migrationBuilder.DropColumn(
                name: "ReceivingProhibited",
                table: "Domains");

            migrationBuilder.DropColumn(
                name: "RequireDmarcReporting",
                table: "Domains");

            migrationBuilder.DropColumn(
                name: "SendingProhibited",
                table: "Domains");
        }
    }
}
