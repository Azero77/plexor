using System.Text.Json;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Enroll;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.GrantCourseAccess;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Services;
using AlphaZero.Modules.Courses.Infrastructure.Persistance;
using AlphaZero.Modules.Courses.Infrastructure.Repositories;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Enrollments;

/// <summary>Purchase parity at the shared Courses grant seam.</summary>
public class GrantCourseAccessCommandHandlerTests : IDisposable
{
    private readonly ICourseRepository _courseRepository = Substitute.For<ICourseRepository>();
    private readonly IEnrollmentRepository _enrollmentRepository = Substitute.For<IEnrollmentRepository>();
    private readonly ISender _mediator = Substitute.For<ISender>();
    private readonly AppDbContext _dbContext;
    private readonly GrantCourseAccessCommandHandler _handler;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid CourseId = Guid.NewGuid();
    private static readonly Guid PurchaseId = Guid.NewGuid();

    public GrantCourseAccessCommandHandlerTests()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(TenantId);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"grant-{Guid.NewGuid()}").Options;
        _dbContext = new TestCoursesDbContext(options, tenantProvider);
        IFailedProvisioningRecordRepository failed = new FailedProvisioningRecordRepository(_dbContext);

        _handler = new GrantCourseAccessCommandHandler(
            _courseRepository, _enrollmentRepository, failed,
            new CoursePlanSelector(), _mediator,
            Substitute.For<ILogger<GrantCourseAccessCommandHandler>>());
    }

    public void Dispose() => _dbContext.Dispose();

    private static GrantCourseAccessCommand PurchaseCommand(JsonDocument? metadata) =>
        new(PurchaseId, CourseAccessSourceType.Purchase, UserId, TenantId,
            ResourceArn.ForCourse(TenantId, CourseId).ToString(), metadata);

    private void SetupSinglePlanCourse(out Guid planId, out Guid principalId, int? accessWindowDays = null)
    {
        principalId = Guid.NewGuid();
        var course = Course.Create(CourseId, TenantId, "Physics 101", "Desc", Guid.NewGuid()).Value;
        planId = course.AddPlan("Standard", principalId, accessWindowDays).Value.Id;
        var builder = Substitute.For<ICourseQueryBuilder>();
        builder.WithPlans(Arg.Any<bool>()).Returns(builder);
        builder.ExecuteAsync(Arg.Any<CancellationToken>()).Returns(course);
        _courseRepository.Query(CourseId).Returns(builder);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);
        _mediator.Send(Arg.Any<EnrollInCourseCommand>(), Arg.Any<CancellationToken>())
            .Returns((ErrorOr<Guid>)Guid.NewGuid());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(30)]
    public async Task Handle_Should_EnrollPurchaseSource_PassingPlanIdAndPlanPrincipal(int? accessWindowDays)
    {
        SetupSinglePlanCourse(out var planId, out var principalId, accessWindowDays);
        using var metadata = JsonDocument.Parse($$"""{"plan":"{{planId}}"}""");

        var result = await _handler.Handle(PurchaseCommand(metadata), CancellationToken.None);

        result.IsError.Should().BeFalse();
        await _mediator.Received(1).Send(
            Arg.Is<EnrollInCourseCommand>(c =>
                c.StudentId == UserId &&
                c.CourseId == CourseId &&
                c.CoursePlanPrincipalId == principalId &&
                c.CoursePlanId == planId),
            Arg.Any<CancellationToken>());
        (await _dbContext.FailedProvisioningRecords.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_Should_ParkPurchaseFailure_AndAlwaysReturnSuccess()
    {
        var invalidArn = ResourceArn.Create($"az:library:{TenantId}:libraries/library/{Guid.NewGuid()}").Value;
        var command = new GrantCourseAccessCommand(PurchaseId, CourseAccessSourceType.Purchase, UserId, TenantId,
            invalidArn.ToString());

        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        var parked = await _dbContext.FailedProvisioningRecords.SingleAsync();
        parked.SourceType.Should().Be(CourseAccessSourceType.Purchase);
        parked.SourceId.Should().Be(PurchaseId);
        parked.RetryCount.Should().Be(1);
    }

    private sealed class TestCoursesDbContext(DbContextOptions<AppDbContext> options, ITenantProvider tenantProvider)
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
