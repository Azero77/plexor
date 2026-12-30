using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlphaZero.Modules.Courses.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class CourseAssetsCompositeReuseAndPreviewFlags : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CourseAssets_ResourceArn",
                schema: "Courses",
                table: "CourseAssets");

            migrationBuilder.DropColumn(
                name: "PassingScore",
                schema: "Courses",
                table: "CurriculumResources");

            migrationBuilder.AddColumn<bool>(
                name: "IsPreview",
                schema: "Courses",
                table: "CurriculumResources",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AlterColumn<bool>(
                name: "IsPublic",
                schema: "Courses",
                table: "CurriculumResources",
                type: "boolean",
                nullable: true,
                defaultValue: false,
                oldClrType: typeof(bool),
                oldType: "boolean",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CourseAssets_TenantId_CourseId_ResourceArn",
                schema: "Courses",
                table: "CourseAssets",
                columns: new[] { "TenantId", "CourseId", "ResourceArn" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CourseAssets_TenantId_CourseId_ResourceArn",
                schema: "Courses",
                table: "CourseAssets");

            migrationBuilder.DropColumn(
                name: "IsPreview",
                schema: "Courses",
                table: "CurriculumResources");

            migrationBuilder.AlterColumn<bool>(
                name: "IsPublic",
                schema: "Courses",
                table: "CurriculumResources",
                type: "boolean",
                nullable: true,
                oldClrType: typeof(bool),
                oldType: "boolean",
                oldNullable: true,
                oldDefaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "PassingScore",
                schema: "Courses",
                table: "CurriculumResources",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CourseAssets_ResourceArn",
                schema: "Courses",
                table: "CourseAssets",
                column: "ResourceArn",
                unique: true);
        }
    }
}
