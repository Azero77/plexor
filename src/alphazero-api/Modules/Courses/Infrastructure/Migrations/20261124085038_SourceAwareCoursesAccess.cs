using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AlphaZero.Modules.Courses.Infrastructure.Migrations
{
    /// <summary>
    /// Source-aware Courses access: failure records and revocation saga state move from
    /// AccessCodeId to (TenantId, SourceType, SourceId). Existing rows are AccessCode-sourced.
    /// </summary>
    public partial class SourceAwareCoursesAccess : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // --- Failed provisioning records -------------------------------------------------
            migrationBuilder.DropIndex(
                name: "IX_FailedProvisioningRecords_TenantId_AccessCodeId",
                schema: "Courses",
                table: "FailedProvisioningRecords");

            migrationBuilder.AddColumn<string>(
                name: "SourceType",
                schema: "Courses",
                table: "FailedProvisioningRecords",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            // Backfill before enforcing NOT NULL and before the new conflicting index is built.
            migrationBuilder.Sql("""
                UPDATE "Courses"."FailedProvisioningRecords"
                SET "SourceType" = 'AccessCode'
                WHERE "SourceType" IS NULL;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "SourceType",
                schema: "Courses",
                table: "FailedProvisioningRecords",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldNullable: true);

            migrationBuilder.RenameColumn(
                name: "AccessCodeId",
                schema: "Courses",
                table: "FailedProvisioningRecords",
                newName: "SourceId");

            migrationBuilder.CreateIndex(
                name: "IX_FailedProvisioningRecords_TenantId_SourceType_SourceId",
                schema: "Courses",
                table: "FailedProvisioningRecords",
                columns: new[] { "TenantId", "SourceType", "SourceId" },
                unique: true);

            // --- Revocation saga state --------------------------------------------------------
            migrationBuilder.AddColumn<string>(
                name: "SourceType", schema: "Courses", table: "CourseRevocationStates",
                type: "text", nullable: true);
            migrationBuilder.AddColumn<Guid>(
                name: "SourceId", schema: "Courses", table: "CourseRevocationStates",
                type: "uuid", nullable: true);
            migrationBuilder.AddColumn<Guid>(
                name: "TenantId", schema: "Courses", table: "CourseRevocationStates",
                type: "uuid", nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "CauseType", schema: "Courses", table: "CourseRevocationStates",
                type: "text", nullable: true);
            migrationBuilder.AddColumn<Guid>(
                name: "CauseId", schema: "Courses", table: "CourseRevocationStates",
                type: "uuid", nullable: true);
            migrationBuilder.AddColumn<Guid>(
                name: "AuditReference", schema: "Courses", table: "CourseRevocationStates",
                type: "uuid", nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Courses"."CourseRevocationStates"
                SET "SourceType" = 'AccessCode',
                    "SourceId" = "AccessCodeId",
                    "CauseType" = 'LibraryAccessCodeRevocation',
                    "CauseId" = "AccessCodeId",
                    "AuditReference" = "CorrelationId"
                WHERE "SourceType" IS NULL;
                """);

            // ResourceArn format: az:course:{tenantGuid}:course/{courseId}. Only a parseable
            // tenant segment is safe to backfill.
            migrationBuilder.Sql("""
                UPDATE "Courses"."CourseRevocationStates"
                SET "TenantId" = split_part("ResourceArn", ':', 3)::uuid
                WHERE "TenantId" IS NULL
                  AND split_part("ResourceArn", ':', 3) ~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$';
                """);

            // Saga state is retryable operational state, not financial history. A row whose
            // tenant cannot be recovered from the stored ARN cannot be trusted to scope a
            // revoke, so it is removed here; a fresh revocation event recreates it safely.
            migrationBuilder.Sql("""
                DELETE FROM "Courses"."CourseRevocationStates" WHERE "TenantId" IS NULL;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "SourceType", schema: "Courses", table: "CourseRevocationStates",
                type: "text", nullable: false,
                oldClrType: typeof(string), oldType: "text", oldNullable: true);
            migrationBuilder.AlterColumn<Guid>(
                name: "SourceId", schema: "Courses", table: "CourseRevocationStates",
                type: "uuid", nullable: false,
                oldClrType: typeof(Guid), oldType: "uuid", oldNullable: true);
            migrationBuilder.AlterColumn<Guid>(
                name: "TenantId", schema: "Courses", table: "CourseRevocationStates",
                type: "uuid", nullable: false,
                oldClrType: typeof(Guid), oldType: "uuid", oldNullable: true);

            migrationBuilder.DropColumn(
                name: "AccessCodeId", schema: "Courses", table: "CourseRevocationStates");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Production rollback disables the new consumers rather than rewriting data; this
            // Down only restores the old shape. Purchase-sourced rows cannot round-trip to an
            // AccessCodeId field, so their AccessCodeId is left empty.
            migrationBuilder.DropIndex(
                name: "IX_FailedProvisioningRecords_TenantId_SourceType_SourceId",
                schema: "Courses",
                table: "FailedProvisioningRecords");

            migrationBuilder.RenameColumn(
                name: "SourceId", schema: "Courses", table: "FailedProvisioningRecords",
                newName: "AccessCodeId");
            migrationBuilder.DropColumn(name: "SourceType", schema: "Courses", table: "FailedProvisioningRecords");
            migrationBuilder.CreateIndex(
                name: "IX_FailedProvisioningRecords_TenantId_AccessCodeId",
                schema: "Courses", table: "FailedProvisioningRecords",
                columns: new[] { "TenantId", "AccessCodeId" }, unique: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AccessCodeId", schema: "Courses", table: "CourseRevocationStates",
                type: "uuid", nullable: false, defaultValue: Guid.Empty);
            migrationBuilder.Sql("""
                UPDATE "Courses"."CourseRevocationStates"
                SET "AccessCodeId" = "SourceId" WHERE "SourceType" = 'AccessCode';
                """);

            migrationBuilder.DropColumn(name: "AuditReference", schema: "Courses", table: "CourseRevocationStates");
            migrationBuilder.DropColumn(name: "CauseId", schema: "Courses", table: "CourseRevocationStates");
            migrationBuilder.DropColumn(name: "CauseType", schema: "Courses", table: "CourseRevocationStates");
            migrationBuilder.DropColumn(name: "SourceId", schema: "Courses", table: "CourseRevocationStates");
            migrationBuilder.DropColumn(name: "SourceType", schema: "Courses", table: "CourseRevocationStates");
            migrationBuilder.DropColumn(name: "TenantId", schema: "Courses", table: "CourseRevocationStates");
        }
    }
}
