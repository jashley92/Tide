using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tide.Migrations.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class AiDraftRoute : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Ceiling",
                table: "AiDrafts",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "OnOurNetwork",
                table: "AiDrafts",
                type: "bit",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Ceiling",
                table: "AiDrafts");

            migrationBuilder.DropColumn(
                name: "OnOurNetwork",
                table: "AiDrafts");
        }
    }
}
