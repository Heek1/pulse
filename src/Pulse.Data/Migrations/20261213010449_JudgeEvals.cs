using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// Model-graded evaluators (docs/decisions/0044): a judge's settings and last
    /// error on its evaluator, the queue of sampled calls waiting for it, and what
    /// it spends per day. Removing an evaluator removes its queue and its usage.
    /// </summary>
    public partial class JudgeEvals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_evaluators_kind",
                table: "evaluators");

            migrationBuilder.AddColumn<string>(
                name: "criterion",
                table: "evaluators",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "daily_limit",
                table: "evaluators",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "judge_model",
                table: "evaluators",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "judge_provider",
                table: "evaluators",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "last_error",
                table: "evaluators",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_error_at",
                table: "evaluators",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "sample_percent",
                table: "evaluators",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "eval_queue",
                columns: table => new
                {
                    evaluator_id = table.Column<Guid>(type: "uuid", nullable: false),
                    trace_id = table.Column<Guid>(type: "uuid", nullable: false),
                    span_id = table.Column<long>(type: "bigint", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    retention_days = table.Column<short>(type: "smallint", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    enqueued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_eval_queue", x => new { x.evaluator_id, x.trace_id, x.span_id });
                    table.ForeignKey(
                        name: "fk_eval_queue_evaluators_evaluator_id",
                        column: x => x.evaluator_id,
                        principalTable: "evaluators",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "evaluator_usage",
                columns: table => new
                {
                    evaluator_id = table.Column<Guid>(type: "uuid", nullable: false),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    calls = table.Column<int>(type: "integer", nullable: false),
                    input_tokens = table.Column<long>(type: "bigint", nullable: false),
                    output_tokens = table.Column<long>(type: "bigint", nullable: false),
                    cost_usd = table.Column<decimal>(type: "numeric(18,8)", precision: 18, scale: 8, nullable: false),
                    unpriced = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_evaluator_usage", x => new { x.evaluator_id, x.day });
                    table.ForeignKey(
                        name: "fk_evaluator_usage_evaluators_evaluator_id",
                        column: x => x.evaluator_id,
                        principalTable: "evaluators",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_evaluators_daily_limit",
                table: "evaluators",
                sql: "daily_limit IS NULL OR daily_limit BETWEEN 1 AND 10000");

            migrationBuilder.AddCheckConstraint(
                name: "ck_evaluators_judge_provider",
                table: "evaluators",
                sql: "judge_provider IS NULL OR judge_provider IN ('openai', 'anthropic')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_evaluators_judge_set",
                table: "evaluators",
                sql: "kind <> 'judge' OR (criterion IS NOT NULL AND judge_provider IS NOT NULL AND judge_model IS NOT NULL AND sample_percent IS NOT NULL AND daily_limit IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_evaluators_kind",
                table: "evaluators",
                sql: "kind IN ('rule', 'judge')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_evaluators_sample_percent",
                table: "evaluators",
                sql: "sample_percent IS NULL OR sample_percent BETWEEN 1 AND 100");

            migrationBuilder.CreateIndex(
                name: "ix_eval_queue_next_attempt_at",
                table: "eval_queue",
                column: "next_attempt_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "eval_queue");

            migrationBuilder.DropTable(
                name: "evaluator_usage");

            migrationBuilder.DropCheckConstraint(
                name: "ck_evaluators_daily_limit",
                table: "evaluators");

            migrationBuilder.DropCheckConstraint(
                name: "ck_evaluators_judge_provider",
                table: "evaluators");

            migrationBuilder.DropCheckConstraint(
                name: "ck_evaluators_judge_set",
                table: "evaluators");

            migrationBuilder.DropCheckConstraint(
                name: "ck_evaluators_kind",
                table: "evaluators");

            migrationBuilder.DropCheckConstraint(
                name: "ck_evaluators_sample_percent",
                table: "evaluators");

            migrationBuilder.Sql("DELETE FROM evaluators WHERE kind = 'judge';");

            migrationBuilder.DropColumn(
                name: "criterion",
                table: "evaluators");

            migrationBuilder.DropColumn(
                name: "daily_limit",
                table: "evaluators");

            migrationBuilder.DropColumn(
                name: "judge_model",
                table: "evaluators");

            migrationBuilder.DropColumn(
                name: "judge_provider",
                table: "evaluators");

            migrationBuilder.DropColumn(
                name: "last_error",
                table: "evaluators");

            migrationBuilder.DropColumn(
                name: "last_error_at",
                table: "evaluators");

            migrationBuilder.DropColumn(
                name: "sample_percent",
                table: "evaluators");

            migrationBuilder.AddCheckConstraint(
                name: "ck_evaluators_kind",
                table: "evaluators",
                sql: "kind IN ('rule')");
        }
    }
}
