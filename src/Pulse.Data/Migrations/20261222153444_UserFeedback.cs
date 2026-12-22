using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// What people thought of traces (docs/decisions/0051): at most one row per rated
    /// trace, so the table is not partitioned; the worker deletes expired rows.
    /// </summary>
    public partial class UserFeedback : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "trace_feedback",
                columns: table => new
                {
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    trace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    retention_days = table.Column<short>(type: "smallint", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    rating = table.Column<short>(type: "smallint", nullable: false),
                    comment = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    rated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_trace_feedback", x => new { x.project_id, x.trace_id });
                    table.CheckConstraint("ck_trace_feedback_rating", "rating IN (0, 1)");
                    table.ForeignKey(
                        name: "fk_trace_feedback_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_trace_feedback_project_id_day",
                table: "trace_feedback",
                columns: new[] { "project_id", "day" });

            migrationBuilder.CreateIndex(
                name: "ix_trace_feedback_retention_days_day",
                table: "trace_feedback",
                columns: new[] { "retention_days", "day" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "trace_feedback");
        }
    }
}
