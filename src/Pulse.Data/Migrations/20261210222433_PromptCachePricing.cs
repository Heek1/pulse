using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// Prompt cache prices per model, and the cache tokens and savings of each span
    /// and per-minute rollup (docs/decisions/0042). The span and rollup tables are
    /// written with raw SQL by the ingest path, so their columns are added here by
    /// hand; adding a nullable column, or one with a constant default, rewrites no rows.
    /// </summary>
    public partial class PromptCachePricing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                ALTER TABLE spans
                    ADD COLUMN cache_read_tokens  integer,
                    ADD COLUMN cache_write_tokens integer,
                    ADD COLUMN cache_saved_usd    numeric(14,8);

                ALTER TABLE rollups_minute
                    ADD COLUMN cache_read_tokens  bigint        NOT NULL DEFAULT 0,
                    ADD COLUMN cache_write_tokens bigint        NOT NULL DEFAULT 0,
                    ADD COLUMN cache_saved_usd    numeric(18,8) NOT NULL DEFAULT 0;
                """);

            migrationBuilder.AddColumn<decimal>(
                name: "cache_read_per_mtok",
                table: "model_prices",
                type: "numeric(12,6)",
                precision: 12,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "cache_write_long_per_mtok",
                table: "model_prices",
                type: "numeric(12,6)",
                precision: 12,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "cache_write_per_mtok",
                table: "model_prices",
                type: "numeric(12,6)",
                precision: 12,
                scale: 6,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                ALTER TABLE rollups_minute
                    DROP COLUMN IF EXISTS cache_read_tokens,
                    DROP COLUMN IF EXISTS cache_write_tokens,
                    DROP COLUMN IF EXISTS cache_saved_usd;

                ALTER TABLE spans
                    DROP COLUMN IF EXISTS cache_read_tokens,
                    DROP COLUMN IF EXISTS cache_write_tokens,
                    DROP COLUMN IF EXISTS cache_saved_usd;
                """);

            migrationBuilder.DropColumn(
                name: "cache_read_per_mtok",
                table: "model_prices");

            migrationBuilder.DropColumn(
                name: "cache_write_long_per_mtok",
                table: "model_prices");

            migrationBuilder.DropColumn(
                name: "cache_write_per_mtok",
                table: "model_prices");
        }
    }
}
