using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tide.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AddAiDraftCheckCounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Bullets",
                table: "AiDrafts",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Dropped",
                table: "AiDrafts",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UnknownNumbers",
                table: "AiDrafts",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UnsupportedBullets",
                table: "AiDrafts",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Bullets",
                table: "AiDrafts");

            migrationBuilder.DropColumn(
                name: "Dropped",
                table: "AiDrafts");

            migrationBuilder.DropColumn(
                name: "UnknownNumbers",
                table: "AiDrafts");

            migrationBuilder.DropColumn(
                name: "UnsupportedBullets",
                table: "AiDrafts");
        }
    }
}
