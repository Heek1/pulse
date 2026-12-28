using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// What tells one error from another, on every failed span, and an index over
    /// those spans alone (docs/decisions/0055). Partitions created later get it from
    /// the parent table.
    /// </summary>
    public partial class ErrorFingerprints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                ALTER TABLE spans
                    ADD COLUMN error_fingerprint uuid;

                CREATE INDEX ix_spans_errors ON spans (project_id, error_fingerprint, started_at)
                    WHERE error_fingerprint IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                DROP INDEX IF EXISTS ix_spans_errors;

                ALTER TABLE spans
                    DROP COLUMN IF EXISTS error_fingerprint;
                """);
        }
    }
}
