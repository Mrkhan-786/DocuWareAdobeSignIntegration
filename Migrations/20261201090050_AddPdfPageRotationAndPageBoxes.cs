using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocuWareAdobeSignIntegration.Migrations
{
    /// <inheritdoc />
    public partial class AddPdfPageRotationAndPageBoxes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "CropBoxBottom",
                table: "DocumentLayoutPages",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "CropBoxLeft",
                table: "DocumentLayoutPages",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "CropBoxRight",
                table: "DocumentLayoutPages",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "CropBoxTop",
                table: "DocumentLayoutPages",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "MediaBoxBottom",
                table: "DocumentLayoutPages",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "MediaBoxLeft",
                table: "DocumentLayoutPages",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "MediaBoxRight",
                table: "DocumentLayoutPages",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<double>(
                name: "MediaBoxTop",
                table: "DocumentLayoutPages",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<int>(
                name: "Rotation",
                table: "DocumentLayoutPages",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CropBoxBottom",
                table: "DocumentLayoutPages");

            migrationBuilder.DropColumn(
                name: "CropBoxLeft",
                table: "DocumentLayoutPages");

            migrationBuilder.DropColumn(
                name: "CropBoxRight",
                table: "DocumentLayoutPages");

            migrationBuilder.DropColumn(
                name: "CropBoxTop",
                table: "DocumentLayoutPages");

            migrationBuilder.DropColumn(
                name: "MediaBoxBottom",
                table: "DocumentLayoutPages");

            migrationBuilder.DropColumn(
                name: "MediaBoxLeft",
                table: "DocumentLayoutPages");

            migrationBuilder.DropColumn(
                name: "MediaBoxRight",
                table: "DocumentLayoutPages");

            migrationBuilder.DropColumn(
                name: "MediaBoxTop",
                table: "DocumentLayoutPages");

            migrationBuilder.DropColumn(
                name: "Rotation",
                table: "DocumentLayoutPages");
        }
    }
}
