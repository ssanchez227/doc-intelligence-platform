using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocIntel.Data.Migrations
{
    /// <inheritdoc />
    // M3: ingestion status on every version, and one outbox row per existing document
    // so the worker indexes what was checked in before M3. Written by hand: Smart App
    // Control blocked the EF tool from loading the new shared library on the workstation.
    public partial class IngestionStatus : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "IndexError",
                table: "Versions",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IndexStatus",
                table: "Versions",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Pending");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "IndexedAt",
                table: "Versions",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.Sql(
                "INSERT INTO IndexOutbox (DocumentId, Reason, CreatedAt, Attempts) " +
                "SELECT Id, 'backfill', SYSDATETIMEOFFSET(), 0 FROM Documents;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The backfill outbox rows stay: rows are never deleted.
            migrationBuilder.DropColumn(
                name: "IndexError",
                table: "Versions");

            migrationBuilder.DropColumn(
                name: "IndexStatus",
                table: "Versions");

            migrationBuilder.DropColumn(
                name: "IndexedAt",
                table: "Versions");
        }
    }
}
