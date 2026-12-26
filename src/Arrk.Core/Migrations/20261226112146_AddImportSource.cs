using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arrk.Core.Migrations
{
    /// <inheritdoc />
    public partial class AddImportSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Every pre-existing row is a device upload staged from a browser, so backfill "device".
            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "TvUploadRecord",
                type: "TEXT",
                maxLength: 16,
                nullable: false,
                defaultValue: "device");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Source",
                table: "TvUploadRecord");
        }
    }
}
