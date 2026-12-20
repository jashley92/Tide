using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tide.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RotationCycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsException",
                table: "RotationWeeks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateOnly>(
                name: "JoinsOn",
                table: "RotationMembers",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "LeavesOn",
                table: "RotationMembers",
                type: "TEXT",
                nullable: true);

            // Someone taken out of the rotation is one who left it: before any week the cycle gives.
            migrationBuilder.Sql("UPDATE RotationMembers SET LeavesOn = '2000-01-03' WHERE IsActive = 0");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "RotationMembers");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsException",
                table: "RotationWeeks");

            migrationBuilder.DropColumn(
                name: "JoinsOn",
                table: "RotationMembers");

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "RotationMembers",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            // Back to taken out: whoever has a leaving week, read before it goes.
            migrationBuilder.Sql("UPDATE RotationMembers SET IsActive = 0 WHERE LeavesOn IS NOT NULL");

            migrationBuilder.DropColumn(
                name: "LeavesOn",
                table: "RotationMembers");
        }
    }
}
