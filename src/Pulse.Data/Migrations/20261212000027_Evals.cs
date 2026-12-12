using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// Evaluators and their results (docs/decisions/0044). Results are written by the
    /// ingest path with raw SQL and partitioned like <c>spans</c>, by retention class
    /// and then by day, so the partition manager drops them with the spans they
    /// checked. Their key is the evaluator and the span, so a span is checked once.
    /// </summary>
    public partial class Evals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "evaluators",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    kind = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    rule = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    value = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    span_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    model = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_evaluators", x => x.id);
                    table.CheckConstraint("ck_evaluators_kind", "kind IN ('rule')");
                    table.CheckConstraint("ck_evaluators_rule", "rule IS NULL OR rule IN ('contains', 'not_contains', 'matches', 'json', 'max_length')");
                    table.CheckConstraint("ck_evaluators_rule_set", "kind <> 'rule' OR rule IS NOT NULL");
                    table.ForeignKey(
                        name: "fk_evaluators_projects_project_id",
                        column: x => x.project_id,
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_evaluators_project_id_created_at",
                table: "evaluators",
                columns: new[] { "project_id", "created_at" });

            migrationBuilder.Sql(
                """
                CREATE TABLE eval_results (
                    project_id      uuid        NOT NULL,
                    retention_days  smallint    NOT NULL,
                    day             date        NOT NULL,
                    evaluator_id    uuid        NOT NULL,
                    trace_id        uuid        NOT NULL,
                    span_id         bigint      NOT NULL,
                    span_name       text        NOT NULL,
                    model           text,
                    started_at      timestamptz NOT NULL,
                    passed          boolean     NOT NULL,
                    reason          text        NOT NULL CHECK (char_length(reason) <= 500),
                    evaluated_at    timestamptz NOT NULL,
                    CONSTRAINT pk_eval_results PRIMARY KEY (project_id, evaluator_id, trace_id, span_id, day, retention_days)
                ) PARTITION BY LIST (retention_days);

                CREATE INDEX ix_eval_results_evaluator_started ON eval_results (project_id, evaluator_id, started_at DESC);
                CREATE INDEX ix_eval_results_trace ON eval_results (project_id, trace_id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE eval_results;");

            migrationBuilder.DropTable(
                name: "evaluators");
        }
    }
}
