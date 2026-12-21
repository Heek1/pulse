using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pulse.Data.Migrations
{
    /// <summary>
    /// Finds the traces of one session without scanning the window
    /// (docs/decisions/0049). It covers only traces that have a session, and
    /// partitions created later get it from the parent table.
    /// </summary>
    public partial class SessionIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                CREATE INDEX ix_traces_session ON traces (project_id, session_ref, started_at)
                    WHERE session_ref IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS ix_traces_session;");
        }
    }
}
