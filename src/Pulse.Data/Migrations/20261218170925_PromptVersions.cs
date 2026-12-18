using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// The prompt each model call ran with, on its span and on the eval verdicts
    /// about it, and hourly rollups per prompt version (docs/decisions/0048). The
    /// tables are written with raw SQL by the ingest path, so the columns are added
    /// by hand; nullable columns rewrite no rows. The index covers only spans with a
    /// prompt, and partitions created later get it from the parent table.
    /// </summary>
    public partial class PromptVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                ALTER TABLE spans
                    ADD COLUMN prompt_name    text,
                    ADD COLUMN prompt_version text;

                CREATE INDEX ix_spans_prompt ON spans (project_id, prompt_name, prompt_version, started_at DESC)
                    WHERE prompt_name IS NOT NULL;

                ALTER TABLE eval_results
                    ADD COLUMN prompt_name    text,
                    ADD COLUMN prompt_version text;

                CREATE TABLE prompt_rollups_hour (
                    project_id        uuid             NOT NULL,
                    bucket            timestamptz      NOT NULL,
                    prompt_name       text             NOT NULL,
                    prompt_version    text             NOT NULL,
                    model             text             NOT NULL,
                    calls             integer          NOT NULL,
                    priced_calls      integer          NOT NULL,
                    errors            integer          NOT NULL,
                    input_tokens      bigint           NOT NULL,
                    output_tokens     bigint           NOT NULL,
                    cost_usd          numeric(18,8)    NOT NULL,
                    duration_ms_sum   double precision NOT NULL,
                    latency_histogram integer[]        NOT NULL,
                    CONSTRAINT pk_prompt_rollups_hour PRIMARY KEY (project_id, bucket, prompt_name, prompt_version, model),
                    CONSTRAINT ck_prompt_rollups_hour_counts
                        CHECK (calls > 0 AND priced_calls BETWEEN 0 AND calls AND errors BETWEEN 0 AND calls)
                );

                CREATE INDEX ix_prompt_rollups_hour_bucket ON prompt_rollups_hour USING brin (bucket);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP TABLE IF EXISTS prompt_rollups_hour;

                ALTER TABLE eval_results
                    DROP COLUMN IF EXISTS prompt_name,
                    DROP COLUMN IF EXISTS prompt_version;

                DROP INDEX IF EXISTS ix_spans_prompt;

                ALTER TABLE spans
                    DROP COLUMN IF EXISTS prompt_name,
                    DROP COLUMN IF EXISTS prompt_version;
                """);
        }
    }
}
