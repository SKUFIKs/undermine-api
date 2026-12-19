using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddSurveyModeAndRatings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_applications_campaign_id_telegram_id",
                table: "applications");

            migrationBuilder.DropCheckConstraint(
                name: "CK_applications_status",
                table: "applications");

            migrationBuilder.DropCheckConstraint(
                name: "CK_application_questions_type",
                table: "application_questions");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "announced_at",
                table: "application_campaigns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "completion_message",
                table: "application_campaigns",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "kind",
                table: "application_campaigns",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "recruitment");

            migrationBuilder.CreateIndex(
                name: "UX_applications_completed_campaign_telegram",
                table: "applications",
                columns: new[] { "campaign_id", "telegram_id" },
                unique: true,
                filter: "status = 'completed'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_applications_status",
                table: "applications",
                sql: "status IN ('pending', 'in_review', 'approved', 'rejected', 'withdrawn', 'completed')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_application_questions_type",
                table: "application_questions",
                sql: "question_type IN ('text', 'number', 'single_choice', 'multi_choice', 'confirm', 'rating')");

            migrationBuilder.CreateIndex(
                name: "IX_application_campaigns_status_announce_on_open_announced_at_~",
                table: "application_campaigns",
                columns: new[] { "status", "announce_on_open", "announced_at", "starts_at" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_application_campaigns_kind",
                table: "application_campaigns",
                sql: "kind IN ('recruitment', 'survey')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_applications_completed_campaign_telegram",
                table: "applications");

            migrationBuilder.DropCheckConstraint(
                name: "CK_applications_status",
                table: "applications");

            migrationBuilder.DropCheckConstraint(
                name: "CK_application_questions_type",
                table: "application_questions");

            migrationBuilder.DropIndex(
                name: "IX_application_campaigns_status_announce_on_open_announced_at_~",
                table: "application_campaigns");

            migrationBuilder.DropCheckConstraint(
                name: "CK_application_campaigns_kind",
                table: "application_campaigns");

            migrationBuilder.DropColumn(
                name: "announced_at",
                table: "application_campaigns");

            migrationBuilder.DropColumn(
                name: "completion_message",
                table: "application_campaigns");

            migrationBuilder.DropColumn(
                name: "kind",
                table: "application_campaigns");

            migrationBuilder.CreateIndex(
                name: "IX_applications_campaign_id_telegram_id",
                table: "applications",
                columns: new[] { "campaign_id", "telegram_id" },
                unique: true,
                filter: "status IN ('pending', 'in_review')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_applications_status",
                table: "applications",
                sql: "status IN ('pending', 'in_review', 'approved', 'rejected', 'withdrawn')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_application_questions_type",
                table: "application_questions",
                sql: "question_type IN ('text', 'number', 'single_choice', 'multi_choice', 'confirm')");
        }
    }
}
