using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace UnderMineApi.Migrations
{
    /// <inheritdoc />
    public partial class AddUserPermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "permissions_json",
                table: "application_campaigns",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "permissions_json",
                table: "access_grants",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "permissions_json",
                table: "application_campaigns");

            migrationBuilder.DropColumn(
                name: "permissions_json",
                table: "access_grants");
        }
    }
}
