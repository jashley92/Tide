using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tide.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WebhookCeiling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "CeilingCarriedOver",
                table: "Webhooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Format",
                table: "Webhooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "MaxTlp",
                table: "Webhooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "SkipAboveCeiling",
                table: "Webhooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Teams",
                table: "Webhooks",
                type: "TEXT",
                maxLength: 1110,
                nullable: true);

            // A hook made before hooks had their own ceiling keeps the one it was held to: the team edition's, as saved by
            // an administrator, or else AMBER+STRICT, the default (and never RED, which a hook can't carry). The job holds a
            // hook to the lower of its own and the team edition's, so where a lower default is configured, that still
            // holds: nothing changes until an administrator lowers it. The page asks for a review until the hook is saved.
            migrationBuilder.Sql("""
                UPDATE Webhooks SET CeilingCarriedOver = 1, MaxTlp = COALESCE((
                    SELECT CASE UPPER(Value) WHEN 'CLEAR' THEN 0 WHEN 'GREEN' THEN 1 WHEN 'AMBER' THEN 2 END
                    FROM Settings WHERE [Key] = 'Distribution:TeamMaxTlp'), 3);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CeilingCarriedOver",
                table: "Webhooks");

            migrationBuilder.DropColumn(
                name: "Format",
                table: "Webhooks");

            migrationBuilder.DropColumn(
                name: "MaxTlp",
                table: "Webhooks");

            migrationBuilder.DropColumn(
                name: "SkipAboveCeiling",
                table: "Webhooks");

            migrationBuilder.DropColumn(
                name: "Teams",
                table: "Webhooks");
        }
    }
}
