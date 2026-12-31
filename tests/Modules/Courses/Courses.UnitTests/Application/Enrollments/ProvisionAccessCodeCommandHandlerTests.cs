using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Enroll;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.ProvisionAccessCode;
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

public class ProvisionAccessCodeCommandHandlerTests : IDisposable
{
    private readonly ICourseRepository _courseRepository = Substitute.For<ICourseRepository>();
    private readonly IEnrollmentRepository _enrollmentRepository = Substitute.For<IEnrollmentRepository>();
    private readonly ISender _mediator = Substitute.For<ISender>();
    private readonly CoursePlanSelector _planSelector = new();
    private readonly ILogger<AlphaZero.Modules.Courses.Application.Enrollments.Commands.GrantCourseAccess.GrantCourseAccessCommandHandler> _logger =
        Substitute.For<ILogger<AlphaZero.Modules.Courses.Application.Enrollments.Commands.GrantCourseAccess.GrantCourseAccessCommandHandler>>();
    private readonly ProvisionAccessCodeCommandHandler _handler;
    private readonly AppDbContext _dbContext;
    private readonly IFailedProvisioningRecordRepository _failedProvisioningRepository;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid CourseId = Guid.NewGuid();
    private static readonly Guid AccessCodeId = Guid.NewGuid();

    public ProvisionAccessCodeCommandHandlerTests()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(TenantId);

        var dbName = $"courses-provision-{Guid.NewGuid()}";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        _dbContext = new TestCoursesDbContext(options, tenantProvider);
        _failedProvisioningRepository = new FailedProvisioningRecordRepository(_dbContext);

        _handler = new ProvisionAccessCodeCommandHandler(
            _courseRepository,
            _enrollmentRepository,
            _failedProvisioningRepository,
            _planSelector,
            _mediator,
            _logger);
    }

    public void Dispose() => _dbContext.Dispose();

    private static ProvisionAccessCodeCommand CreateCommand(ResourceArn arn, System.Text.Json.JsonDocument? metadata = null) =>
        new(AccessCodeId, UserId, arn, TenantId, metadata);

    private void SetupQuery(Course? course)
    {
        var builder = Substitute.For<ICourseQueryBuilder>();
        builder.WithPlans(Arg.Any<bool>()).Returns(builder);
        builder.ExecuteAsync(Arg.Any<CancellationToken>()).Returns(course);
        _courseRepository.Query(Arg.Any<Guid>()).Returns(builder);
    }

    [Fact]
    public async Task Handle_Should_EnsurePrincipalAndCreateEnrollment_WhenValid()
    {
        var targetArn = ResourceArn.ForCourse(TenantId, CourseId);
        var principalId = Guid.NewGuid();
        var course = Course.Create(CourseId, TenantId, "Physics 101", "Desc", Guid.NewGuid()).Value;
        var planResult = course.AddPlan("Standard", principalId, accessWindowDays: 30);
        planResult.IsError.Should().BeFalse();

        SetupQuery(course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);
        var expectedEnrollmentId = Guid.NewGuid();
        _mediator.Send(Arg.Any<EnrollInCourseCommand>(), Arg.Any<CancellationToken>())
            .Returns((ErrorOr<Guid>)expectedEnrollmentId);

        var result = await _handler.Handle(CreateCommand(targetArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        await _mediator.Received().Send(
            Arg.Is<EnrollInCourseCommand>(c =>
                c.StudentId == UserId &&
                c.CourseId == CourseId &&
                c.CoursePlanPrincipalId == principalId &&
                c.CoursePlanId == planResult.Value.Id),
            Arg.Any<CancellationToken>());
        (await _dbContext.FailedProvisioningRecords.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_Should_BeIdempotent_WhenStudentAlreadyEnrolled()
    {
        var targetArn = ResourceArn.ForCourse(TenantId, CourseId);
        var existingEnrollment = Enrollment.Create(Guid.NewGuid(), TenantId, UserId, CourseId).Value;
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(existingEnrollment);

        var result = await _handler.Handle(CreateCommand(targetArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        await _mediator.DidNotReceive().Send(Arg.Any<EnrollInCourseCommand>(), Arg.Any<CancellationToken>());
        (await _dbContext.FailedProvisioningRecords.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_Should_BeIdempotent_WhenDuplicateDeliveryReturnsEnrollmentExistsConflict()
    {
        var targetArn = ResourceArn.ForCourse(TenantId, CourseId);
        var principalId = Guid.NewGuid();
        var course = Course.Create(CourseId, TenantId, "Physics 101", "Desc", Guid.NewGuid()).Value;
        var planResult = course.AddPlan("Standard", principalId, null);
        planResult.IsError.Should().BeFalse();

        SetupQuery(course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);
        _mediator.Send(Arg.Any<EnrollInCourseCommand>(), Arg.Any<CancellationToken>())
            .Returns(Error.Conflict("Enrollment.Exists", "Student is already enrolled in this course."));

        var result = await _handler.Handle(CreateCommand(targetArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        (await _dbContext.FailedProvisioningRecords.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_Should_ParkFailedProvisioning_WhenTargetResourceArnIsInvalid()
    {
        var invalidArn = ResourceArn.Create($"az:library:{TenantId}:libraries/library/{Guid.NewGuid()}").Value;

        var result = await _handler.Handle(CreateCommand(invalidArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var failedRecords = await _dbContext.FailedProvisioningRecords.ToListAsync();
        failedRecords.Should().ContainSingle();
        var record = failedRecords.First();
        record.TenantId.Should().Be(TenantId);
        record.SourceId.Should().Be(AccessCodeId);
        record.SourceType.Should().Be(CourseAccessSourceType.AccessCode);
        record.UserId.Should().Be(UserId);
        record.Status.Should().Be(ProvisioningStatus.Failed);
        record.FailureReason.Should().Contain("Invalid or malformed target resource ARN");
    }

    [Fact]
    public async Task Handle_Should_ParkFailedProvisioning_WhenCourseNotFound()
    {
        var targetArn = ResourceArn.ForCourse(TenantId, CourseId);
        SetupQuery(null);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        var result = await _handler.Handle(CreateCommand(targetArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var failedRecords = await _dbContext.FailedProvisioningRecords.ToListAsync();
        failedRecords.Should().ContainSingle();
        failedRecords.First().FailureReason.Should().Contain($"Course '{CourseId}' was not found");
    }

    [Fact]
    public async Task Handle_Should_ParkFailedProvisioning_WhenNoPlansExistOnCourse()
    {
        var targetArn = ResourceArn.ForCourse(TenantId, CourseId);
        var course = Course.Create(CourseId, TenantId, "Physics 101", "Desc", Guid.NewGuid()).Value;
        SetupQuery(course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        var result = await _handler.Handle(CreateCommand(targetArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var failedRecords = await _dbContext.FailedProvisioningRecords.ToListAsync();
        failedRecords.Should().ContainSingle();
        failedRecords.First().FailureReason.Should().Contain("No plan could be resolved");
    }

    [Fact]
    public async Task Handle_Should_ActivateSpecificPlan_FromMetadata_WhenCourseHasMultiplePlans()
    {
        var targetArn = ResourceArn.ForCourse(TenantId, CourseId);
        var course = Course.Create(CourseId, TenantId, "Physics 101", "Desc", Guid.NewGuid()).Value;
        var premiumPrincipalId = Guid.NewGuid();
        var premiumResult = course.AddPlan("Premium", premiumPrincipalId, accessWindowDays: 30);
        premiumResult.IsError.Should().BeFalse();
        var basicResult = course.AddPlan("Basic", Guid.NewGuid(), null);
        basicResult.IsError.Should().BeFalse();

        SetupQuery(course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);
        _mediator.Send(Arg.Any<EnrollInCourseCommand>(), Arg.Any<CancellationToken>())
            .Returns((ErrorOr<Guid>)Guid.NewGuid());

        using var metadata = System.Text.Json.JsonDocument.Parse($"{{\"plan\":\"{premiumResult.Value.Id}\"}}");
        var result = await _handler.Handle(CreateCommand(targetArn, metadata), CancellationToken.None);

        result.IsError.Should().BeFalse();
        await _mediator.Received(1).Send(
            Arg.Is<EnrollInCourseCommand>(c => c.CoursePlanPrincipalId == premiumPrincipalId),
            Arg.Any<CancellationToken>());
        (await _dbContext.FailedProvisioningRecords.ToListAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Handle_Should_ParkFailedProvisioning_WhenMultiplePlansAndNoReference()
    {
        var targetArn = ResourceArn.ForCourse(TenantId, CourseId);
        var course = Course.Create(CourseId, TenantId, "Physics 101", "Desc", Guid.NewGuid()).Value;
        course.AddPlan("Standard", Guid.NewGuid(), null).IsError.Should().BeFalse();
        course.AddPlan("Premium", Guid.NewGuid(), null).IsError.Should().BeFalse();

        SetupQuery(course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        var result = await _handler.Handle(CreateCommand(targetArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var failedRecords = await _dbContext.FailedProvisioningRecords.ToListAsync();
        failedRecords.Should().ContainSingle();
        failedRecords.First().FailureReason.Should().Contain($"has 2 plans but the access code does not specify one");
        await _mediator.DidNotReceive().Send(Arg.Any<EnrollInCourseCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ParkFailedProvisioning_WhenMetadataPlanUnknown()
    {
        var targetArn = ResourceArn.ForCourse(TenantId, CourseId);
        var course = Course.Create(CourseId, TenantId, "Physics 101", "Desc", Guid.NewGuid()).Value;
        course.AddPlan("Standard", Guid.NewGuid(), null).IsError.Should().BeFalse();

        SetupQuery(course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        var unknownPlanId = Guid.NewGuid();
        using var metadata = System.Text.Json.JsonDocument.Parse($"{{\"plan\":\"{unknownPlanId}\"}}");
        var result = await _handler.Handle(CreateCommand(targetArn, metadata), CancellationToken.None);

        result.IsError.Should().BeFalse();
        var failedRecords = await _dbContext.FailedProvisioningRecords.ToListAsync();
        failedRecords.Should().ContainSingle();
        failedRecords.First().FailureReason.Should().Contain($"Plan '{unknownPlanId}' was not found");
        await _mediator.DidNotReceive().Send(Arg.Any<EnrollInCourseCommand>(), Arg.Any<CancellationToken>());
    }

    private sealed class TestCoursesDbContext : AppDbContext
    {
        public TestCoursesDbContext(DbContextOptions<AppDbContext> options, ITenantProvider tenantProvider)
            : base(options, tenantProvider)
        {
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<Enrollment>().Ignore(e => e.Progress);
            modelBuilder.Entity<Course>().Ignore(c => c.ActiveItemsBitmask);
        }
    }
}
