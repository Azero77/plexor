using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Shared.Infrastructure.Tenats;
using Courses.Tests.Integration.Abstractions;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Courses.Tests.Integration;

public sealed class CoursesMigrationTests(ApiFactory factory) : BaseIntegrationTest(factory)
{
    [Fact]
    public async Task Course_plan_catalog_migration_is_discovered_and_applied()
    {
        await using var connection = new NpgsqlConnection(Factory.DbConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT count(*)
            FROM information_schema.columns
            WHERE table_schema = 'Courses'
              AND table_name = 'CoursePlans'
              AND column_name IN ('CatalogSourceVersion', 'IsRemoved');
            """, connection);

        ((long)(await command.ExecuteScalarAsync())!).Should().Be(2);

        DbContext.Database.GetMigrations().Should()
            .Contain("20261122120000_AddCoursePlanCatalogVersion");
    }

    [Fact]
    public async Task Source_aware_courses_access_migration_applies_backfill_ready_schema()
    {
        await using var connection = new NpgsqlConnection(Factory.DbConnectionString);
        await connection.OpenAsync();

        await using var columns = new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'Courses'
              AND ((table_name = 'FailedProvisioningRecords' AND column_name IN ('SourceType', 'SourceId'))
                OR (table_name = 'CourseRevocationStates' AND column_name IN ('TenantId', 'SourceType', 'SourceId', 'CauseType', 'CauseId', 'AuditReference')))
            """, connection);
        ((long)(await columns.ExecuteScalarAsync())!).Should().Be(8);

        await using var oldColumn = new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_schema = 'Courses' AND column_name = 'AccessCodeId'
              AND table_name IN ('FailedProvisioningRecords', 'CourseRevocationStates')
            """, connection);
        ((long)(await oldColumn.ExecuteScalarAsync())!).Should().Be(0);

        await using var uniqueIndex = new NpgsqlCommand("""
            SELECT count(*) FROM pg_indexes
            WHERE schemaname = 'Courses'
              AND indexname = 'IX_FailedProvisioningRecords_TenantId_SourceType_SourceId'
            """, connection);
        ((long)(await uniqueIndex.ExecuteScalarAsync())!).Should().Be(1);

        DbContext.Database.GetMigrations().Should()
            .Contain("20261124085038_SourceAwareCoursesAccess");
    }

    [Fact]
    public async Task UniqueIndex_SameGuidAcrossSourcesIsAllowed_ButSameSourceCollides()
    {
        await using var connection = new NpgsqlConnection(Factory.DbConnectionString);
        await connection.OpenAsync();

        var tenantId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();

        async Task Insert(string sourceType)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO "Courses"."FailedProvisioningRecords"
                    ("Id", "TenantId", "SourceType", "SourceId", "UserId", "TargetResourceArn",
                     "FailureReason", "Status", "RetryCount", "CreatedAt", "LastAttemptedAt")
                VALUES (@id, @tenant, @sourceType, @sourceId, @user, 'arn', 'reason', 'Failed', 1, now(), now())
                """, connection);
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("tenant", tenantId);
            command.Parameters.AddWithValue("sourceType", sourceType);
            command.Parameters.AddWithValue("sourceId", sourceId);
            command.Parameters.AddWithValue("user", Guid.NewGuid());
            await command.ExecuteNonQueryAsync();
        }

        await Insert("AccessCode");
        await Insert("Purchase");

        var act = async () => await Insert("Purchase");
        await act.Should().ThrowAsync<PostgresException>().Where(e => e.SqlState == "23505");
    }

    [Fact]
    public async Task Source_aware_migration_backfills_legacy_rows_and_enforces_new_identity()
    {
        // A scratch database on this factory's container: migrate to the last pre-Slice-2
        // shape, insert AccessCode-shaped legacy rows, then apply the source-aware migration.
        var scratchDb = $"courses_backfill_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection(Factory.DbConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{scratchDb}\"", admin);
            await create.ExecuteNonQueryAsync();
        }

        var scratchConnectionString = new NpgsqlConnectionStringBuilder(Factory.DbConnectionString)
        {
            Database = scratchDb
        }.ConnectionString;

        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(scratchConnectionString).Options;
            var tenantProvider = new TestTenantProvider(new HttpContextAccessor(), new AmbientTenantContext());
            await using var scratch = new AppDbContext(options, tenantProvider);
            await scratch.Database.MigrateAsync("20261105230107_FailProvisioningRecordsUniqueTenantCode");

            var tenantA = Guid.NewGuid();
            var tenantB = Guid.NewGuid();
            var codeA = Guid.NewGuid();
            var codeB = Guid.NewGuid();
            var courseA = Guid.NewGuid();
            var correlationA = Guid.NewGuid();
            var correlationB = Guid.NewGuid();
            var correlationTransient = Guid.NewGuid();

            await using (var connection = new NpgsqlConnection(scratchConnectionString))
            {
                await connection.OpenAsync();

                await using var failures = new NpgsqlCommand("""
                    INSERT INTO "Courses"."FailedProvisioningRecords"
                        ("Id", "AccessCodeId", "UserId", "TargetResourceArn", "FailureReason", "Status",
                         "RetryCount", "CreatedAt", "LastAttemptedAt", "TenantId")
                    VALUES (@failureA, @codeA, @user, 'arn', 'expired', 'Failed', 3, now(), now(), @tenantA),
                           (@failureB, @codeB, @user, 'arn', 'expired', 'Paused', 7, now(), now(), @tenantB)
                    """, connection);
                failures.Parameters.AddWithValue("failureA", Guid.NewGuid());
                failures.Parameters.AddWithValue("failureB", Guid.NewGuid());
                failures.Parameters.AddWithValue("codeA", codeA);
                failures.Parameters.AddWithValue("codeB", codeB);
                failures.Parameters.AddWithValue("user", Guid.NewGuid());
                failures.Parameters.AddWithValue("tenantA", tenantA);
                failures.Parameters.AddWithValue("tenantB", tenantB);
                await failures.ExecuteNonQueryAsync();

                // Two rows with a parseable tenant ARN, one transient row whose ARN cannot be scoped.
                await using var sagas = new NpgsqlCommand("""
                    INSERT INTO "Courses"."CourseRevocationStates"
                        ("CorrelationId", "CurrentState", "UserId", "AccessCodeId", "ResourceArn", "CreatedAt")
                    VALUES (@correlationA, 'RevokingEnrollment', @user, @codeA, @arnA, now()),
                           (@correlationB, 'RevokingEnrollment', @user, @codeB, @arnB, now()),
                           (@correlationTransient, 'RevokingEnrollment', @user, @codeA, 'not-an-arn', now())
                    """, connection);
                sagas.Parameters.AddWithValue("correlationA", correlationA);
                sagas.Parameters.AddWithValue("correlationB", correlationB);
                sagas.Parameters.AddWithValue("correlationTransient", correlationTransient);
                sagas.Parameters.AddWithValue("codeA", codeA);
                sagas.Parameters.AddWithValue("codeB", codeB);
                sagas.Parameters.AddWithValue("user", Guid.NewGuid());
                sagas.Parameters.AddWithValue("arnA", $"az:course:{tenantA}:courses/course/{courseA}");
                sagas.Parameters.AddWithValue("arnB", $"az:course:{tenantB}:courses/course/{Guid.NewGuid()}");
                await sagas.ExecuteNonQueryAsync();
            }

            await scratch.Database.MigrateAsync("20261124085038_SourceAwareCoursesAccess");

            await using var verify = new NpgsqlConnection(scratchConnectionString);
            await verify.OpenAsync();

            async Task<long> Scalar(string sql, params (string Name, object Value)[] parameters)
            {
                await using var command = new NpgsqlCommand(sql, verify);
                foreach (var (name, value) in parameters)
                    command.Parameters.AddWithValue(name, value);
                return (long)(await command.ExecuteScalarAsync())!;
            }

            // Failure rows: backfilled identity, retry state and status untouched, no rows lost.
            (await Scalar("""
                SELECT count(*) FROM "Courses"."FailedProvisioningRecords"
                WHERE "SourceType" = 'AccessCode' AND "SourceId" = @codeA
                  AND "RetryCount" = 3 AND "Status" = 'Failed'
                """, ("codeA", codeA))).Should().Be(1);
            (await Scalar("""
                SELECT count(*) FROM "Courses"."FailedProvisioningRecords"
                WHERE "SourceType" = 'AccessCode' AND "SourceId" = @codeB
                  AND "RetryCount" = 7 AND "Status" = 'Paused'
                """, ("codeB", codeB))).Should().Be(1);
            (await Scalar("SELECT count(*) FROM \"Courses\".\"FailedProvisioningRecords\"")).Should().Be(2);

            // Saga rows: identity + tenant derived from the ARN, cause facts preserved,
            // and the unresolvable transient row removed.
            (await Scalar("""
                SELECT count(*) FROM "Courses"."CourseRevocationStates"
                WHERE "CorrelationId" = @correlation AND "SourceType" = 'AccessCode' AND "SourceId" = @code
                  AND "TenantId" = @tenant AND "CauseType" = 'LibraryAccessCodeRevocation'
                  AND "CauseId" = @code AND "AuditReference" = @correlation
                """, ("correlation", correlationA), ("code", codeA), ("tenant", tenantA))).Should().Be(1);
            (await Scalar("""
                SELECT count(*) FROM "Courses"."CourseRevocationStates"
                WHERE "CorrelationId" = @correlation AND "TenantId" = @tenant AND "SourceId" = @code
                """, ("correlation", correlationB), ("tenant", tenantB), ("code", codeB))).Should().Be(1);
            (await Scalar("""
                SELECT count(*) FROM "Courses"."CourseRevocationStates"
                WHERE "CorrelationId" = @correlation
                """, ("correlation", correlationTransient))).Should().Be(0);
            (await Scalar("SELECT count(*) FROM \"Courses\".\"CourseRevocationStates\"")).Should().Be(2);

            // The new unique identity rejects a duplicate triple.
            await using (var duplicate = new NpgsqlCommand("""
                INSERT INTO "Courses"."FailedProvisioningRecords"
                    ("Id", "TenantId", "SourceType", "SourceId", "UserId", "TargetResourceArn",
                     "FailureReason", "Status", "RetryCount", "CreatedAt", "LastAttemptedAt")
                VALUES (@id, @tenant, 'AccessCode', @code, @user, 'arn', 'reason', 'Failed', 1, now(), now())
                """, verify))
            {
                duplicate.Parameters.AddWithValue("id", Guid.NewGuid());
                duplicate.Parameters.AddWithValue("tenant", tenantA);
                duplicate.Parameters.AddWithValue("code", codeA);
                duplicate.Parameters.AddWithValue("user", Guid.NewGuid());
                var act = async () => await duplicate.ExecuteNonQueryAsync();
                await act.Should().ThrowAsync<PostgresException>().Where(e => e.SqlState == "23505");
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(Factory.DbConnectionString);
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{scratchDb}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Removed_plan_can_be_replaced_with_the_same_name()
    {
        var course = Course.Create(Guid.NewGuid(), Guid.NewGuid(), "Math 101", null, Guid.NewGuid()).Value;
        course.AddSection("Section");
        var firstPlan = course.AddPlan("Standard", Guid.NewGuid()).Value;
        DbContext.Courses.Add(course);
        await DbContext.SaveChangesAsync();

        course.RemovePlan(firstPlan.Id).IsError.Should().BeFalse();
        await DbContext.SaveChangesAsync();

        course.AddPlan("Standard", Guid.NewGuid()).IsError.Should().BeFalse();
        await DbContext.SaveChangesAsync();

        (await DbContext.Set<Course>().IgnoreQueryFilters().CountAsync(c => c.Id == course.Id)).Should().Be(1);
    }
}
