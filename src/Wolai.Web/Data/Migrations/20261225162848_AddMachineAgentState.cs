using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wolai.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMachineAgentState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AgentPairingToken",
                table: "Machines",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AgentPairingTokenExpiresAt",
                table: "Machines",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AgentToken",
                table: "Machines",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AgentTokenIssuedAt",
                table: "Machines",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "IdleTimeoutSeconds",
                table: "Machines",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSeenAt",
                table: "Machines",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MachineAgentCommands",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    MachineId = table.Column<Guid>(type: "uuid", nullable: false),
                    Type = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeliveredAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResultNote = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MachineAgentCommands", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MachineAgentCommands_Machines_MachineId",
                        column: x => x.MachineId,
                        principalTable: "Machines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MachineAgentCommands_MachineId_Status",
                table: "MachineAgentCommands",
                columns: new[] { "MachineId", "Status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MachineAgentCommands");

            migrationBuilder.DropColumn(
                name: "AgentPairingToken",
                table: "Machines");

            migrationBuilder.DropColumn(
                name: "AgentPairingTokenExpiresAt",
                table: "Machines");

            migrationBuilder.DropColumn(
                name: "AgentToken",
                table: "Machines");

            migrationBuilder.DropColumn(
                name: "AgentTokenIssuedAt",
                table: "Machines");

            migrationBuilder.DropColumn(
                name: "IdleTimeoutSeconds",
                table: "Machines");

            migrationBuilder.DropColumn(
                name: "LastSeenAt",
                table: "Machines");
        }
    }
}
