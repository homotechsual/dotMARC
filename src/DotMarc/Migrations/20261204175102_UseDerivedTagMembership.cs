using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class UseDerivedTagMembership : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The physical foreign keys remain cascading on DomainTagManual. The EF model
            // must not issue deletes against derived rows exposed by the DomainTag view.
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'Cannot downgrade intent tags; restore a pre-upgrade backup instead.'; END $$;");
        }
    }
}
