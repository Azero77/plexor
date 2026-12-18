using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Courses.Infrastructure.Repositories;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure.Repositories;

public class FailedProvisioningRecordRepositorySourceTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid SharedId = Guid.NewGuid();

    private static (FailedProvisioningRecordRepository repo, TestDbContext db) Build()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(TenantId);
        var db = new TestDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"source-{Guid.NewGuid()}").Options,
            tenantProvider);
        return (new FailedProvisioningRecordRepository(db), db);
    }

    [Fact]
    public async Task SameGuid_FromDifferentSources_DoesNotCollide_AndRetriesAreIsolated()
    {
        var (repo, db) = Build();
        using (db)
        {
            await repo.ParkFailureAsync(TenantId, CourseAccessSourceType.AccessCode, SharedId, Guid.NewGuid(), "arn", "first", default);
            await repo.ParkFailureAsync(TenantId, CourseAccessSourceType.Purchase, SharedId, Guid.NewGuid(), "arn", "second", default);
            await repo.ParkFailureAsync(TenantId, CourseAccessSourceType.Purchase, SharedId, Guid.NewGuid(), "arn", "retry", default);

            var rows = await db.FailedProvisioningRecords.ToListAsync();
            rows.Should().HaveCount(2);
            rows.Single(r => r.SourceType == CourseAccessSourceType.AccessCode).RetryCount.Should().Be(1);
            rows.Single(r => r.SourceType == CourseAccessSourceType.Purchase).RetryCount.Should().Be(2);
        }
    }

    [Fact]
    public async Task SameSourceId_InDifferentTenants_DoesNotCollide()
    {
        var (repo, db) = Build();
        using (db)
        {
            await repo.ParkFailureAsync(TenantId, CourseAccessSourceType.Purchase, SharedId, Guid.NewGuid(), "arn", "one", default);
            await repo.ParkFailureAsync(Guid.NewGuid(), CourseAccessSourceType.Purchase, SharedId, Guid.NewGuid(), "arn", "two", default);

            (await db.FailedProvisioningRecords.IgnoreQueryFilters().ToListAsync()).Should().HaveCount(2);
        }
    }

    [Fact]
    public async Task ReconciliationRead_ReturnsOnlyAccessCodeRecords()
    {
        var (repo, db) = Build();
        using (db)
        {
            await repo.ParkFailureAsync(TenantId, CourseAccessSourceType.AccessCode, SharedId, Guid.NewGuid(), "arn", "code", default);
            await repo.ParkFailureAsync(TenantId, CourseAccessSourceType.Purchase, SharedId, Guid.NewGuid(), "arn", "purchase", default);

            var result = await repo.GetUnprovisionedByTenantAndAccessCodesAsync(TenantId, [SharedId], default);

            result.Should().ContainSingle().Which.SourceType.Should().Be(CourseAccessSourceType.AccessCode);
        }
    }

    private sealed class TestDbContext(DbContextOptions<AppDbContext> options, ITenantProvider tenantProvider)
        : AppDbContext(options, tenantProvider)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Enrollment>().Ignore(e => e.Progress);
            modelBuilder.Entity<Course>().Ignore(c => c.ActiveItemsBitmask);
        }
    }
}
