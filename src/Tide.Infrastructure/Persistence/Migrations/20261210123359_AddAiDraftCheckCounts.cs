using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tide.Infrastructure.Persistence.Migrations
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
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Dropped",
                table: "AiDrafts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UnknownNumbers",
                table: "AiDrafts",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "UnsupportedBullets",
                table: "AiDrafts",
                type: "INTEGER",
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
