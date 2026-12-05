using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// Hourly counts of what the SDK's Privacy Shield masked, by kind and span name
    /// (docs/decisions/0025). Counts only: no value, placeholder or trace id is kept here.
    /// Like <c>rollups_minute</c>, the table is written with raw SQL by the ingest path
    /// and is not part of the EF model.
    /// </summary>
    public partial class PrivacyRollups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE TABLE privacy_rollups_hour (
                    project_id uuid        NOT NULL,
                    bucket     timestamptz NOT NULL,
                    kind       text        NOT NULL,
                    span_name  text        NOT NULL,
                    masked     bigint      NOT NULL,
                    spans      integer     NOT NULL,
                    CONSTRAINT pk_privacy_rollups_hour PRIMARY KEY (project_id, bucket, kind, span_name),
                    CONSTRAINT ck_privacy_rollups_hour_kind CHECK (kind ~ '^[a-z][a-z0-9_]{0,31}$'),
                    CONSTRAINT ck_privacy_rollups_hour_counts CHECK (masked > 0 AND spans > 0)
                );

                CREATE INDEX ix_privacy_rollups_hour_bucket ON privacy_rollups_hour USING brin (bucket);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS privacy_rollups_hour;");
        }
    }
}
