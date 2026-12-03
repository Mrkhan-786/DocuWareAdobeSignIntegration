using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DocuWareAdobeSignIntegration.Migrations
{
    /// <inheritdoc />
    public partial class AddDocumentLayoutTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DocumentLayouts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    TemplateName = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    TemplateKey = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CreatedByUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentLayouts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "DocumentLayoutFields",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DocumentLayoutId = table.Column<Guid>(type: "TEXT", nullable: false),
                    FieldName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    FieldType = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false),
                    SignerNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    PageNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    X = table.Column<double>(type: "REAL", nullable: false),
                    Y = table.Column<double>(type: "REAL", nullable: false),
                    Width = table.Column<double>(type: "REAL", nullable: false),
                    Height = table.Column<double>(type: "REAL", nullable: false),
                    IsRequired = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentLayoutFields", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DocumentLayoutFields_DocumentLayouts_DocumentLayoutId",
                        column: x => x.DocumentLayoutId,
                        principalTable: "DocumentLayouts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DocumentLayoutPages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DocumentLayoutId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PageNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    PageWidth = table.Column<double>(type: "REAL", nullable: false),
                    PageHeight = table.Column<double>(type: "REAL", nullable: false),
                    MeasurementUnit = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false, defaultValue: "Points")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentLayoutPages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DocumentLayoutPages_DocumentLayouts_DocumentLayoutId",
                        column: x => x.DocumentLayoutId,
                        principalTable: "DocumentLayouts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentLayoutFields_DocumentLayoutId_PageNumber",
                table: "DocumentLayoutFields",
                columns: new[] { "DocumentLayoutId", "PageNumber" });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentLayoutPages_DocumentLayoutId_PageNumber",
                table: "DocumentLayoutPages",
                columns: new[] { "DocumentLayoutId", "PageNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DocumentLayouts_TemplateKey",
                table: "DocumentLayouts",
                column: "TemplateKey",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DocumentLayoutFields");

            migrationBuilder.DropTable(
                name: "DocumentLayoutPages");

            migrationBuilder.DropTable(
                name: "DocumentLayouts");
        }
    }
}
