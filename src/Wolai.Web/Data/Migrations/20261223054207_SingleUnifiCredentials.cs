using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Wolai.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class SingleUnifiCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsSingleton",
                table: "UnifiCredentials",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.CreateIndex(
                name: "IX_UnifiCredentials_IsSingleton",
                table: "UnifiCredentials",
                column: "IsSingleton",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_UnifiCredentials_Singleton",
                table: "UnifiCredentials",
                sql: "\"IsSingleton\" = TRUE");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UnifiCredentials_IsSingleton",
                table: "UnifiCredentials");

            migrationBuilder.DropCheckConstraint(
                name: "CK_UnifiCredentials_Singleton",
                table: "UnifiCredentials");

            migrationBuilder.DropColumn(
                name: "IsSingleton",
                table: "UnifiCredentials");
        }
    }
}
