using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tide.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TeamOverrides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DigestDay",
                table: "Teams",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "DigestTime",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "EscalationOn",
                table: "Teams",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "ReminderTime",
                table: "Teams",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SlaP1Days",
                table: "Teams",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SlaP2Days",
                table: "Teams",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SlaP3Days",
                table: "Teams",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SlaP4Days",
                table: "Teams",
                type: "INTEGER",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DigestDay",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "DigestTime",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "EscalationOn",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "ReminderTime",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "SlaP1Days",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "SlaP2Days",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "SlaP3Days",
                table: "Teams");

            migrationBuilder.DropColumn(
                name: "SlaP4Days",
                table: "Teams");
        }
    }
}
