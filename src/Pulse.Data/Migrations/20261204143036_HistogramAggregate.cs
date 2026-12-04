using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// An aggregate that sums latency histograms, so charts can merge per-minute
    /// rollups into coarser buckets in the database (docs/decisions/0017).
    /// </summary>
    public partial class HistogramAggregate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE AGGREGATE pulse_sum_histograms(integer[]) (
                    SFUNC = pulse_merge_histograms,
                    STYPE = integer[],
                    INITCOND = '{}',
                    COMBINEFUNC = pulse_merge_histograms,
                    PARALLEL = SAFE
                );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP AGGREGATE IF EXISTS pulse_sum_histograms(integer[]);");
        }
    }
}
