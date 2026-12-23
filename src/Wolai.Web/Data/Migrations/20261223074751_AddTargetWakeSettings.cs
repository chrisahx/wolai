using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wolai.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTargetWakeSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxWaitingRequests",
                table: "VirtualModelTarget",
                type: "integer",
                nullable: false,
                defaultValue: 20);

            migrationBuilder.AddColumn<int>(
                name: "ReadinessPollSeconds",
                table: "VirtualModelTarget",
                type: "integer",
                nullable: false,
                defaultValue: 2);

            migrationBuilder.AddColumn<int>(
                name: "ReadinessTimeoutSeconds",
                table: "VirtualModelTarget",
                type: "integer",
                nullable: false,
                defaultValue: 5);

            migrationBuilder.AddColumn<int>(
                name: "RetryAfterSeconds",
                table: "VirtualModelTarget",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<int>(
                name: "WakeCooldownSeconds",
                table: "VirtualModelTarget",
                type: "integer",
                nullable: false,
                defaultValue: 30);

            migrationBuilder.AddColumn<int>(
                name: "WakeDeadlineSeconds",
                table: "VirtualModelTarget",
                type: "integer",
                nullable: false,
                defaultValue: 180);

            migrationBuilder.AddColumn<bool>(
                name: "WakeOnRequest",
                table: "VirtualModelTarget",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaxWaitingRequests",
                table: "VirtualModelTarget");

            migrationBuilder.DropColumn(
                name: "ReadinessPollSeconds",
                table: "VirtualModelTarget");

            migrationBuilder.DropColumn(
                name: "ReadinessTimeoutSeconds",
                table: "VirtualModelTarget");

            migrationBuilder.DropColumn(
                name: "RetryAfterSeconds",
                table: "VirtualModelTarget");

            migrationBuilder.DropColumn(
                name: "WakeCooldownSeconds",
                table: "VirtualModelTarget");

            migrationBuilder.DropColumn(
                name: "WakeDeadlineSeconds",
                table: "VirtualModelTarget");

            migrationBuilder.DropColumn(
                name: "WakeOnRequest",
                table: "VirtualModelTarget");
        }
    }
}
