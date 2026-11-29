using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace backend_stockpilot.Migrations
{
    /// <inheritdoc />
    public partial class AddStockMovementNotes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Notes",
                table: "StockMovements",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Notes",
                table: "StockMovements");
        }
    }
}
