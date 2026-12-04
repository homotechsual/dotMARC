using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class AddSystemIntentTags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Tags_Name",
                table: "Tags");

            migrationBuilder.AddColumn<string>(
                name: "SystemIntentProfile",
                table: "Tags",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Tags_Name",
                table: "Tags",
                column: "Name",
                unique: true,
                filter: "\"SystemIntentProfile\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_Tags_SystemIntentProfile",
                table: "Tags",
                column: "SystemIntentProfile",
                unique: true,
                filter: "\"SystemIntentProfile\" IS NOT NULL");

            migrationBuilder.Sql("""
                ALTER TABLE "Tags" ADD CONSTRAINT "CK_Tags_SystemIntentProfile"
                    CHECK ("SystemIntentProfile" IS NULL OR "SystemIntentProfile" IN ('Active', 'Parked', 'Alias'));
                INSERT INTO "Tags" ("Name", "Color", "SystemIntentProfile")
                VALUES ('Active', 'Primary', 'Active'), ('Parked', 'Secondary', 'Parked'), ('Alias', 'Tertiary', 'Alias');

                CREATE FUNCTION protect_intent_tag() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF OLD."SystemIntentProfile" IS NOT NULL THEN
                        RAISE EXCEPTION 'System-owned intent tags cannot be changed';
                    END IF;
                    IF TG_OP = 'UPDATE' AND NEW."SystemIntentProfile" IS NOT NULL THEN
                        RAISE EXCEPTION 'User tags cannot be converted into system-owned intent tags';
                    END IF;
                    RETURN CASE WHEN TG_OP = 'DELETE' THEN OLD ELSE NEW END;
                END $$;
                CREATE TRIGGER protect_intent_tag BEFORE UPDATE OR DELETE ON "Tags"
                    FOR EACH ROW EXECUTE FUNCTION protect_intent_tag();

                ALTER TABLE "DomainTag" RENAME TO "DomainTagManual";
                CREATE FUNCTION protect_manual_domain_tag() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM "Tags" WHERE "Id" = NEW."TagsId" AND "SystemIntentProfile" IS NOT NULL) THEN
                        RAISE EXCEPTION 'System-owned intent tag membership cannot be changed';
                    END IF;
                    RETURN NEW;
                END $$;
                CREATE TRIGGER protect_manual_domain_tag BEFORE INSERT OR UPDATE ON "DomainTagManual"
                    FOR EACH ROW EXECUTE FUNCTION protect_manual_domain_tag();
                CREATE VIEW "DomainTag" AS
                    SELECT "DomainsId", "TagsId" FROM "DomainTagManual"
                    UNION ALL
                    SELECT d."Id", t."Id"
                    FROM "Domains" d
                    LEFT JOIN LATERAL (
                        SELECT min(g."IntentProfile") AS profile
                        FROM "DomainGroup" dg JOIN "Groups" g ON g."Id" = dg."GroupsId"
                        WHERE dg."DomainsId" = d."Id" AND g."IntentProfile" IS NOT NULL
                        HAVING count(DISTINCT g."IntentProfile") = 1
                    ) inherited ON true
                    JOIN "Tags" t ON t."SystemIntentProfile" = COALESCE(d."IntentProfile", inherited.profile);

                CREATE FUNCTION write_domain_tag() RETURNS trigger LANGUAGE plpgsql AS $$
                DECLARE tag_profile text;
                BEGIN
                    SELECT "SystemIntentProfile" INTO tag_profile FROM "Tags"
                        WHERE "Id" = CASE WHEN TG_OP = 'DELETE' THEN OLD."TagsId" ELSE NEW."TagsId" END;
                    IF tag_profile IS NOT NULL THEN
                        RAISE EXCEPTION 'System-owned intent tag membership cannot be changed';
                    END IF;
                    IF TG_OP = 'INSERT' THEN
                        INSERT INTO "DomainTagManual" ("DomainsId", "TagsId") VALUES (NEW."DomainsId", NEW."TagsId");
                        RETURN NEW;
                    ELSIF TG_OP = 'DELETE' THEN
                        DELETE FROM "DomainTagManual" WHERE "DomainsId" = OLD."DomainsId" AND "TagsId" = OLD."TagsId";
                        RETURN OLD;
                    END IF;
                    RAISE EXCEPTION 'Tag membership updates are not supported';
                END $$;
                CREATE TRIGGER write_domain_tag INSTEAD OF INSERT OR UPDATE OR DELETE ON "DomainTag"
                    FOR EACH ROW EXECUTE FUNCTION write_domain_tag();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'Cannot downgrade intent tags; restore a pre-upgrade backup instead.'; END $$;");
        }
    }
}
