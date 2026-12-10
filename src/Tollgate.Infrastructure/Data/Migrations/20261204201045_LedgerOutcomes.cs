using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tollgate.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Day 3: two ledger outcomes beyond the PRD list, so every request gets a row (FR-AC-01): invalid_request (a body the
    /// gateway cannot read) and gateway_error (an internal error). The ledger is partitioned and excluded from the EF model,
    /// so the check constraint is changed in SQL; PostgreSQL applies it to every partition.
    /// </summary>
    public partial class LedgerOutcomes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE requests DROP CONSTRAINT ck_requests_outcome;
                ALTER TABLE requests ADD CONSTRAINT ck_requests_outcome CHECK (outcome IN ('completed', 'invalid_key', 'model_not_allowed', 'request_too_large', 'rate_limited', 'budget_exceeded', 'blocked', 'guardrail_unavailable', 'provider_unavailable', 'provider_error', 'client_disconnected', 'invalid_request', 'gateway_error'));
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE requests DROP CONSTRAINT ck_requests_outcome;
                ALTER TABLE requests ADD CONSTRAINT ck_requests_outcome CHECK (outcome IN ('completed', 'invalid_key', 'model_not_allowed', 'request_too_large', 'rate_limited', 'budget_exceeded', 'blocked', 'guardrail_unavailable', 'provider_unavailable', 'provider_error', 'client_disconnected'));
                """);
        }
    }
}
