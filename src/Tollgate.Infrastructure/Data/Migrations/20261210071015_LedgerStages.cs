using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tollgate.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Day 5: what the request view (S-05) shows beyond the PRD data model: the time to admission and the time in the
    /// guardrails, and the provider targets tried with the reason for leaving each. The ledger is partitioned and excluded
    /// from the EF model, so the columns are added in SQL; PostgreSQL adds them to every partition. Also an index on the
    /// time alone, for the request log, which lists the newest requests first across all applications.
    /// </summary>
    public partial class LedgerStages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE requests ADD COLUMN admit_ms integer NULL;
                ALTER TABLE requests ADD COLUMN guard_ms integer NULL;
                ALTER TABLE requests ADD COLUMN attempts jsonb NULL;
                CREATE INDEX ix_requests_created_at ON requests (created_at);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP INDEX IF EXISTS ix_requests_created_at;
                ALTER TABLE requests DROP COLUMN attempts;
                ALTER TABLE requests DROP COLUMN guard_ms;
                ALTER TABLE requests DROP COLUMN admit_ms;
                """);
        }
    }
}
