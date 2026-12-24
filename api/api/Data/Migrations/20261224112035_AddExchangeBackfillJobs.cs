using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace api.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddExchangeBackfillJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ExchangeBackfillJobs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    UserId = table.Column<int>(type: "int", nullable: false),
                    AccountId = table.Column<int>(type: "int", nullable: false),
                    Exchange = table.Column<string>(type: "varchar(50)", maxLength: 50, nullable: false),
                    FromDateUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ToDateUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CursorUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Status = table.Column<string>(type: "varchar(30)", maxLength: 30, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    CompletedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    ImportedOrders = table.Column<int>(type: "int", nullable: false),
                    ImportedDeposits = table.Column<int>(type: "int", nullable: false),
                    ImportedWithdrawals = table.Column<int>(type: "int", nullable: false),
                    ImportedTransfers = table.Column<int>(type: "int", nullable: false),
                    SkippedItems = table.Column<int>(type: "int", nullable: false),
                    LastOrderId = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: true),
                    ConsecutiveFailures = table.Column<int>(type: "int", nullable: false),
                    ErrorMessage = table.Column<string>(type: "varchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExchangeBackfillJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ExchangeBackfillJobs_Accounts_AccountId",
                        column: x => x.AccountId,
                        principalTable: "Accounts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ExchangeBackfillJobs_AccountId_Exchange",
                table: "ExchangeBackfillJobs",
                columns: new[] { "AccountId", "Exchange" },
                unique: true,
                filter: "[Status] IN ('Queued', 'Running')");

            migrationBuilder.CreateIndex(
                name: "IX_ExchangeBackfillJobs_UserId_AccountId_CreatedAtUtc",
                table: "ExchangeBackfillJobs",
                columns: new[] { "UserId", "AccountId", "CreatedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ExchangeBackfillJobs");
        }
    }
}
