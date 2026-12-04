using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DotMarc.Migrations
{
    /// <inheritdoc />
    public partial class RetireLegacyNotificationSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Migrations run before startup seeding, including on direct upgrades from a pre-rule release.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM "NotificationSettings" WHERE "Id" = 1) THEN
                        RAISE EXCEPTION 'Cannot migrate alert rules: notification settings row 1 is missing.';
                    END IF;
                    IF EXISTS (SELECT 1 FROM "AlertRules" WHERE "DefaultKey" IS NOT NULL AND "DefaultKey" <> "Kind") THEN
                        RAISE EXCEPTION 'Cannot migrate alert rules: a default rule does not match its kind.';
                    END IF;
                    IF EXISTS (
                        SELECT 1 FROM "NotificationSettings"
                        WHERE "Id" = 1 AND (
                            "DmarcAlertMode" NOT IN ('Off', 'WhenItBreaks', 'WheneverItFails') OR
                            "DmarcAuthorizationAlertMode" NOT IN ('Off', 'WhenItBreaks', 'WheneverItFails') OR
                            "TlsrptAlertMode" NOT IN ('Off', 'WhenItBreaks', 'WheneverItFails') OR
                            "SpfAlertMode" NOT IN ('Off', 'WhenItBreaks', 'WheneverItFails') OR
                            "MxAlertMode" NOT IN ('Off', 'WhenItBreaks', 'WheneverItFails') OR
                            "DkimAlertMode" NOT IN ('Off', 'WhenItBreaks', 'WheneverItFails') OR
                            "MtaStsAlertMode" NOT IN ('Off', 'WhenItBreaks', 'WheneverItFails')
                        )
                    ) THEN
                        RAISE EXCEPTION 'Cannot migrate alert rules: an old DNS alert mode is invalid.';
                    END IF;
                END $$;

                CREATE TEMPORARY TABLE legacy_rule_values ON COMMIT DROP AS
                SELECT v.* FROM "NotificationSettings" AS s
                CROSS JOIN LATERAL (VALUES
                    ('MissedReport', 'Missing DMARC report', 'Warning', 0, true, true, NULL::integer,
                        jsonb_build_object('days', s."MissingReportThresholdDays"::text)),
                    ('SuspiciousRejectActivity', 'Suspicious reject activity', 'Warning', 10, true, true, NULL::integer,
                        jsonb_build_object('minimumMessages', s."SuspiciousRejectMinVolume"::text, 'nonBenignPercent', s."SuspiciousRejectNonBenignPercent"::text)),
                    ('TlsrptFailure', 'TLS delivery failures', 'Warning', 20, true, true, NULL::integer, '{}'::jsonb),
                    ('UnexpectedActivityOnNullRoutedDomain', 'Mail activity on a no-sending domain', 'Warning', 30, true, true, NULL::integer, '{}'::jsonb),
                    ('DmarcRecordBroken', 'DMARC record broken', 'Warning', 40, s."DmarcAlertMode" <> 'Off', true, NULL::integer,
                        jsonb_build_object('mode', CASE WHEN s."DmarcAlertMode" = 'WheneverItFails' THEN 'WheneverItFails' ELSE 'WhenItBreaks' END)),
                    ('DmarcAuthorizationBroken', 'DMARC authorization record broken', 'Warning', 50, s."DmarcAuthorizationAlertMode" <> 'Off', true, NULL::integer,
                        jsonb_build_object('mode', CASE WHEN s."DmarcAuthorizationAlertMode" = 'WheneverItFails' THEN 'WheneverItFails' ELSE 'WhenItBreaks' END)),
                    ('TlsrptRecordBroken', 'TLS-RPT record broken', 'Warning', 60, s."TlsrptAlertMode" <> 'Off', true, NULL::integer,
                        jsonb_build_object('mode', CASE WHEN s."TlsrptAlertMode" = 'WheneverItFails' THEN 'WheneverItFails' ELSE 'WhenItBreaks' END)),
                    ('SpfRecordBroken', 'SPF record broken', 'Warning', 70, s."SpfAlertMode" <> 'Off', true, NULL::integer,
                        jsonb_build_object('mode', CASE WHEN s."SpfAlertMode" = 'WheneverItFails' THEN 'WheneverItFails' ELSE 'WhenItBreaks' END)),
                    ('MxRecordBroken', 'MX broken', 'Warning', 80, s."MxAlertMode" <> 'Off', true, NULL::integer,
                        jsonb_build_object('mode', CASE WHEN s."MxAlertMode" = 'WheneverItFails' THEN 'WheneverItFails' ELSE 'WhenItBreaks' END)),
                    ('DkimRecordBroken', 'DKIM broken', 'Warning', 90, s."DkimAlertMode" <> 'Off', true, NULL::integer,
                        jsonb_build_object('mode', CASE WHEN s."DkimAlertMode" = 'WheneverItFails' THEN 'WheneverItFails' ELSE 'WhenItBreaks' END)),
                    ('MtaStsFailing', 'MTA-STS failing', 'Warning', 100, s."MtaStsAlertMode" <> 'Off', true, NULL::integer,
                        jsonb_build_object('mode', CASE WHEN s."MtaStsAlertMode" = 'WheneverItFails' THEN 'WheneverItFails' ELSE 'WhenItBreaks' END)),
                    ('DmarcPolicyWeakened', 'DMARC policy weakened', 'Warning', 110, s."DmarcPolicyWeakenedEnabled", true,
                        CASE WHEN s."AcknowledgeableAutoCloseDays" > 0 THEN s."AcknowledgeableAutoCloseDays" END, '{}'::jsonb),
                    ('DmarcPolicyBelowTarget', 'DMARC policy below target', 'Warning', 120, true, true, NULL::integer, '{}'::jsonb),
                    ('NameserversChanged', 'Nameservers changed', 'Info', 130, s."NameserversChangedEnabled", true,
                        CASE WHEN s."AcknowledgeableAutoCloseDays" > 0 THEN s."AcknowledgeableAutoCloseDays" END, '{}'::jsonb),
                    ('ApiKeyExpiring', 'API key expiring', 'Warning', 140, true, true, NULL::integer, '{}'::jsonb),
                    ('ClientReportFailed', 'Client report failed', 'Warning', 150, true, true, NULL::integer, '{}'::jsonb),
                    ('PsaConnectionLost', 'PSA connection lost', 'Warning', 160, true, true, NULL::integer, '{}'::jsonb),
                    ('NewUnreviewedSender', 'New sender to review', 'Warning', 170, s."NewSenderAlertEnabled", true, NULL::integer,
                        jsonb_build_object('newDays', s."NewSenderDays"::text, 'minimumMessages', s."NewSenderMinVolume"::text, 'underReview', 'decided', 'underReviewDays', '14')),
                    ('UnauthorisedSenderDelivered', 'Unauthorised sender mail delivered', 'Warning', 180, s."UnauthorisedDeliveredAlertEnabled", true, NULL::integer,
                        jsonb_build_object('minimumMessages', s."UnauthorisedDeliveredMinVolume"::text)),
                    ('PassRateLow', 'DMARC pass rate low', 'Warning', 190, true, false, NULL::integer,
                        jsonb_build_object('belowPercent', '90', 'windowDays', '7', 'minimumMessages', '100')),
                    ('VolumeChanged', 'Message volume changed', 'Warning', 200, true, false, NULL::integer,
                        jsonb_build_object('direction', 'drop', 'changePercent', '50', 'windowDays', '7', 'minimumMessages', '100')),
                    ('RejectedMessagesHigh', 'Rejected or quarantined messages high', 'Warning', 210, true, false, NULL::integer,
                        jsonb_build_object('messagesAtLeast', '50', 'windowDays', '7'))
                ) AS v(kind, name, severity, position, legacy_enabled, default_enabled, auto_close_days, parameters)
                WHERE s."Id" = 1;

                UPDATE "AlertRules" AS rule
                SET "ParametersJson" = v.parameters::text,
                    "Enabled" = rule."Enabled" AND v.legacy_enabled,
                    "AutoCloseDays" = COALESCE(rule."AutoCloseDays", v.auto_close_days)
                FROM legacy_rule_values AS v
                WHERE rule."DefaultKey" = v.kind AND rule."ParametersJson" IS NULL;

                UPDATE "AlertRules" SET "ParametersJson" = '{}'
                WHERE "DefaultKey" IS NOT NULL AND "ParametersJson" IS NULL;

                INSERT INTO "AlertRules" ("Kind", "Name", "Severity", "Position", "Enabled", "StopProcessing", "DefaultKey", "AutoCloseDays", "ParametersJson")
                SELECT v.kind, v.name, v.severity, v.position, v.legacy_enabled AND v.default_enabled, true, v.kind, v.auto_close_days, v.parameters::text
                FROM legacy_rule_values AS v
                ON CONFLICT ("DefaultKey") DO NOTHING;

                UPDATE "AlertEvents" AS alert SET "AlertRuleId" = rule."Id"
                FROM "AlertRules" AS rule
                WHERE alert."AlertRuleId" IS NULL AND alert."AlertType" = rule."DefaultKey";

                UPDATE "AlertTicketRules" AS ticket SET "AlertRuleId" = rule."Id"
                FROM "AlertRules" AS rule
                WHERE ticket."AlertRuleId" IS NULL AND ticket."AlertType" = rule."DefaultKey";
                """);

            migrationBuilder.DropColumn(
                name: "AcknowledgeableAutoCloseDays",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "DkimAlertMode",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "DmarcAlertMode",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "DmarcAuthorizationAlertMode",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "DmarcPolicyWeakenedEnabled",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "GenericWebhookEnabled",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "GenericWebhookUrl",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "MissingReportThresholdDays",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "MtaStsAlertMode",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "MxAlertMode",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "NameserversChangedEnabled",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "NewSenderAlertEnabled",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "NewSenderDays",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "NewSenderMinVolume",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "SlackEnabled",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "SlackWebhookUrl",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "SpfAlertMode",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "SuspiciousRejectMinVolume",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "SuspiciousRejectNonBenignPercent",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "TeamsEnabled",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "TeamsWebhookUrl",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "TlsrptAlertMode",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "UnauthorisedDeliveredAlertEnabled",
                table: "NotificationSettings");

            migrationBuilder.DropColumn(
                name: "UnauthorisedDeliveredMinVolume",
                table: "NotificationSettings");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DO $$ BEGIN RAISE EXCEPTION 'Cannot downgrade retired notification settings; restore a pre-upgrade backup instead.'; END $$;");
        }
    }
}
