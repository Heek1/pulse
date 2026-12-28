using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// How long each streamed call took to its first token, and a histogram of it
    /// per minute and model (docs/decisions/0054). Like the columns before them,
    /// these are written with raw SQL by the ingest path; adding a nullable
    /// column, or one with a constant default, rewrites no rows.
    /// </summary>
    public partial class FirstToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                ALTER TABLE spans
                    ADD COLUMN first_token_ms double precision;

                ALTER TABLE rollups_minute
                    ADD COLUMN first_token_histogram integer[] NOT NULL DEFAULT '{}';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                ALTER TABLE rollups_minute
                    DROP COLUMN IF EXISTS first_token_histogram;

                ALTER TABLE spans
                    DROP COLUMN IF EXISTS first_token_ms;
                """);
        }
    }
}
