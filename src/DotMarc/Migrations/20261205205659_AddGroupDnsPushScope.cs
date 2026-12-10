using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddGroupDnsPushScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ScopeGroupId",
                table: "DnsPushBatches",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_DnsPushBatches_StartedBy_ScopeGroupId_CreatedUtc",
                table: "DnsPushBatches",
                columns: new[] { "StartedBy", "ScopeGroupId", "CreatedUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'Cannot downgrade group DNS review scope; restore a pre-upgrade backup instead.'; END $$;");
        }
    }
}
