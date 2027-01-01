using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlphaZero.Modules.Courses.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddCourseRejectionFeedback : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "LastSubmittedBy",
                schema: "Courses",
                table: "Courses",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RejectedOn",
                schema: "Courses",
                table: "Courses",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RejectionReason",
                schema: "Courses",
                table: "Courses",
                type: "character varying(2048)",
                maxLength: 2048,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "LastSubmittedBy",
                schema: "Courses",
                table: "Courses");

            migrationBuilder.DropColumn(
                name: "RejectedOn",
                schema: "Courses",
                table: "Courses");

            migrationBuilder.DropColumn(
                name: "RejectionReason",
                schema: "Courses",
                table: "Courses");
        }
    }
}
