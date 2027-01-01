using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlphaZero.Modules.Assessments.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSubmissionPlacementAndPassingScoreSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Submissions_StudentId_AssessmentId",
                schema: "Assessments",
                table: "Submissions");

            migrationBuilder.AddColumn<Guid>(
                name: "CourseId",
                schema: "Assessments",
                table: "Submissions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "CurriculumItemId",
                schema: "Assessments",
                table: "Submissions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<Guid>(
                name: "CurriculumResourceId",
                schema: "Assessments",
                table: "Submissions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<decimal>(
                name: "PassingScoreSnapshot",
                schema: "Assessments",
                table: "Submissions",
                type: "numeric(10,2)",
                precision: 10,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<Guid>(
                name: "SectionId",
                schema: "Assessments",
                table: "Submissions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_TenantId_StudentId_CourseId_CurriculumResourceId",
                schema: "Assessments",
                table: "Submissions",
                columns: new[] { "TenantId", "StudentId", "CourseId", "CurriculumResourceId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Submissions_TenantId_StudentId_CourseId_CurriculumResourceId",
                schema: "Assessments",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "CourseId",
                schema: "Assessments",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "CurriculumItemId",
                schema: "Assessments",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "CurriculumResourceId",
                schema: "Assessments",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "PassingScoreSnapshot",
                schema: "Assessments",
                table: "Submissions");

            migrationBuilder.DropColumn(
                name: "SectionId",
                schema: "Assessments",
                table: "Submissions");

            migrationBuilder.CreateIndex(
                name: "IX_Submissions_StudentId_AssessmentId",
                schema: "Assessments",
                table: "Submissions",
                columns: new[] { "StudentId", "AssessmentId" });
        }
    }
}
