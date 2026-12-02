using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// High-volume telemetry tables, written with binary COPY by the worker.
    /// EF Core cannot express declarative partitioning, so this migration is
    /// hand-written SQL. Partition children are created by PartitionManager
    /// (docs/decisions/0008).
    /// </summary>
    public partial class TelemetryTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Rollups store a latency histogram per minute instead of p50/p95:
            // percentiles are not additive, histograms are. Merging two batches
            // of the same minute is an element-wise sum.
            migrationBuilder.Sql(
                """
                CREATE FUNCTION pulse_merge_histograms(a integer[], b integer[])
                RETURNS integer[]
                LANGUAGE sql IMMUTABLE PARALLEL SAFE
                AS $$
                    SELECT coalesce(array_agg(coalesce(x, 0) + coalesce(y, 0) ORDER BY i), '{}')
                    FROM unnest(a, b) WITH ORDINALITY AS t(x, y, i)
                $$;
                """);

            // One row per trace. `day` is the UTC day the trace was first
            // received; it is assigned once per trace, so a trace and all of
            // its spans share one partition and expire together.
            migrationBuilder.Sql(
                """
                CREATE TABLE traces (
                    project_id      uuid          NOT NULL,
                    retention_days  smallint      NOT NULL,
                    day             date          NOT NULL,
                    trace_id        uuid          NOT NULL,
                    name            text,
                    started_at      timestamptz   NOT NULL,
                    ended_at        timestamptz,
                    status          smallint      NOT NULL DEFAULT 0,
                    user_ref        text,
                    session_ref     text,
                    tags            text[]        NOT NULL DEFAULT '{}',
                    metadata        jsonb,
                    span_count      integer       NOT NULL DEFAULT 0,
                    error_count     integer       NOT NULL DEFAULT 0,
                    input_tokens    bigint        NOT NULL DEFAULT 0,
                    output_tokens   bigint        NOT NULL DEFAULT 0,
                    total_cost_usd  numeric(14,8) NOT NULL DEFAULT 0,
                    CONSTRAINT pk_traces PRIMARY KEY (project_id, trace_id, day, retention_days)
                ) PARTITION BY LIST (retention_days);

                CREATE INDEX ix_traces_project_started ON traces (project_id, started_at DESC);
                CREATE INDEX ix_traces_tags ON traces USING gin (tags);
                """);

            // The primary key doubles as the idempotency key: a retried batch
            // inserts nothing (ON CONFLICT DO NOTHING via a staging table).
            migrationBuilder.Sql(
                """
                CREATE TABLE spans (
                    project_id      uuid             NOT NULL,
                    retention_days  smallint         NOT NULL,
                    day             date             NOT NULL,
                    trace_id        uuid             NOT NULL,
                    span_id         bigint           NOT NULL,
                    parent_span_id  bigint,
                    kind            smallint         NOT NULL,
                    name            text             NOT NULL,
                    started_at      timestamptz      NOT NULL,
                    ended_at        timestamptz      NOT NULL,
                    duration_ms     double precision NOT NULL,
                    status          smallint         NOT NULL,
                    error_message   text,
                    provider        text,
                    model           text,
                    input_tokens    integer,
                    output_tokens   integer,
                    cost_usd        numeric(14,8),
                    input           jsonb,
                    output          jsonb,
                    attributes      jsonb,
                    CONSTRAINT pk_spans PRIMARY KEY (project_id, trace_id, span_id, day, retention_days)
                ) PARTITION BY LIST (retention_days);

                CREATE INDEX ix_spans_project_started ON spans (project_id, started_at DESC);
                """);

            // Per-minute aggregates of LLM calls; every chart reads these, never raw spans.
            migrationBuilder.Sql(
                """
                CREATE TABLE rollups_minute (
                    project_id        uuid             NOT NULL,
                    bucket            timestamptz      NOT NULL,
                    provider          text             NOT NULL,
                    model             text             NOT NULL,
                    calls             integer          NOT NULL,
                    errors            integer          NOT NULL,
                    input_tokens      bigint           NOT NULL,
                    output_tokens     bigint           NOT NULL,
                    cost_usd          numeric(18,8)    NOT NULL,
                    duration_ms_sum   double precision NOT NULL,
                    latency_histogram integer[]        NOT NULL,
                    CONSTRAINT pk_rollups_minute PRIMARY KEY (project_id, bucket, provider, model)
                );

                CREATE INDEX ix_rollups_minute_bucket ON rollups_minute USING brin (bucket);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TABLE IF EXISTS rollups_minute;
                DROP TABLE IF EXISTS spans;
                DROP TABLE IF EXISTS traces;
                DROP FUNCTION IF EXISTS pulse_merge_histograms(integer[], integer[]);
                """);
        }
    }
}
