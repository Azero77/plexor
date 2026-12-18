using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Deactivate;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Enroll;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using FluentAssertions.Execution;
using MediatR;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Enrollments;

public class EnrollInCourseCommandHandlerTests
{
    private readonly IEnrollmentRepository _enrollmentRepository;
    private readonly ICourseRepository _courseRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IPrincipalLookupService _principalLookupService;
    private readonly ILogger<EnrollInCourseCommandHandler> _logger;
    private readonly EnrollInCourseCommandHandler _handler;

    public EnrollInCourseCommandHandlerTests()
    {
        _enrollmentRepository = Substitute.For<IEnrollmentRepository>();
        _courseRepository = Substitute.For<ICourseRepository>();
        _tenantProvider = Substitute.For<ITenantProvider>();
        _principalLookupService = Substitute.For<IPrincipalLookupService>();
        _principalLookupService
            .GetPrincipalStatusAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(ci => new PrincipalStatusResult(ci.ArgAt<Guid>(0), Exists: true, IsDeleted: false, ci.ArgAt<Guid>(1)));
        _logger = Substitute.For<ILogger<EnrollInCourseCommandHandler>>();
        _handler = new EnrollInCourseCommandHandler(_enrollmentRepository, _courseRepository, _tenantProvider, _principalLookupService, _logger);
    }

    private AlphaZero.Modules.Courses.Domain.Aggregates.Courses.Course BuildCourse()
    {
        var course = AlphaZero.Modules.Courses.Domain.Aggregates.Courses.Course.Create(
            Guid.NewGuid(), Guid.NewGuid(), "Architecture 101", null, Guid.NewGuid()).Value;
        course.AddSection("S1");
        var section = course.Sections.First();
        section.AddItem(Guid.NewGuid(), "L1", "Video", course.AllocateNextBitIndex());
        return course;
    }

    private void SetupCourseQuery(Guid courseId, AlphaZero.Modules.Courses.Domain.Aggregates.Courses.Course? course)
    {
        var builder = Substitute.For<ICourseQueryBuilder>();
        _courseRepository.Query(courseId).Returns(builder);
        builder.WithSections().Returns(builder);
        builder.WithItems(Arg.Any<bool>()).Returns(builder);
        builder.WithResources(Arg.Any<bool>()).Returns(builder);
        builder.WithPlans(Arg.Any<bool>()).Returns(builder);
        builder.ExecuteAsync(Arg.Any<CancellationToken>()).Returns(course);
    }

    [Fact]
    public async Task Handle_Should_Fail_WhenTenantMissing()
    {
        // Arrange
        _tenantProvider.GetTenant().Returns((Guid?)null);
        var command = new EnrollInCourseCommand(Guid.NewGuid(), Guid.NewGuid());

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Tenant.NotFound");
    }

    [Fact]
    public async Task Handle_Should_Fail_WhenCourseNotFound()
    {
        // Arrange
        _tenantProvider.GetTenant().Returns(Guid.NewGuid());
        var courseId = Guid.NewGuid();
        SetupCourseQuery(courseId, null);
        var command = new EnrollInCourseCommand(Guid.NewGuid(), courseId);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Course.NotFound");
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task Handle_Should_FailWithConflict_WhenStudentAlreadyEnrolled()
    {
        // Arrange
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);
        var course = BuildCourse();
        SetupCourseQuery(course.Id, course);

        var existing = Enrollment.Create(Guid.NewGuid(), tenantId, studentId, course.Id).Value;
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(existing);

        var command = new EnrollInCourseCommand(studentId, course.Id);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        using (new AssertionScope())
        {
            result.IsError.Should().BeTrue();
            result.FirstError.Type.Should().Be(ErrorType.Conflict);
            result.FirstError.Code.Should().Be("Enrollment.Exists");
        }
    }

    [Fact]
    public async Task Handle_Should_CreateEnrollment_AndReturnId_WhenCourseExists()
    {
        // Arrange
        _tenantProvider.GetTenant().Returns(Guid.NewGuid());
        var course = BuildCourse();
        SetupCourseQuery(course.Id, course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        var command = new EnrollInCourseCommand(Guid.NewGuid(), course.Id);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        using (new AssertionScope())
        {
            result.IsError.Should().BeFalse();
            result.Value.Should().NotBeEmpty();
        }
        _enrollmentRepository.Received(1).Add(Arg.Is<Enrollment>(e =>
            e.StudentId == command.StudentId &&
            e.CourseId == course.Id &&
            e.Status == EnrollmentStatus.Active));
    }

    [Fact]
    public async Task Handle_Should_PopulateCoursePlanId_AndEmitPlanPrincipal_ForNullWindowSinglePlan()
    {
        var tenantId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);
        var course = BuildCourse();
        var planPrincipalId = Guid.NewGuid();
        var plan = course.AddPlan("Unlimited", planPrincipalId, accessWindowDays: null).Value;
        SetupCourseQuery(course.Id, course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        Enrollment? captured = null;
        _enrollmentRepository.When(r => r.Add(Arg.Any<Enrollment>())).Do(ci => captured = ci.Arg<Enrollment>());

        var command = new EnrollInCourseCommand(Guid.NewGuid(), course.Id);
        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        captured.Should().NotBeNull();
        captured!.CoursePlanId.Should().Be(plan.Id);
        captured.AccessExpiresOn.Should().BeNull();
        captured.DomainEvents.OfType<AlphaZero.Modules.Courses.Domain.Events.EnrollmentCreatedDomainEvent>()
            .Should().ContainSingle(ev => ev.CoursePlanPrincipalId == planPrincipalId);
    }

    [Fact]
    public async Task Handle_Should_PopulateCoursePlanId_AndEmitPlanPrincipal_WhenExplicitCoursePlanIdProvided()
    {
        var tenantId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);
        var course = BuildCourse();
        var p1 = course.AddPlan("Basic", Guid.NewGuid()).Value;
        var p2Principal = Guid.NewGuid();
        var p2 = course.AddPlan("Pro", p2Principal, accessWindowDays: 30).Value;
        SetupCourseQuery(course.Id, course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        Enrollment? captured = null;
        _enrollmentRepository.When(r => r.Add(Arg.Any<Enrollment>())).Do(ci => captured = ci.Arg<Enrollment>());

        var command = new EnrollInCourseCommand(Guid.NewGuid(), course.Id, CoursePlanId: p2.Id);
        var result = await _handler.Handle(command, CancellationToken.None);

        result.IsError.Should().BeFalse();
        captured.Should().NotBeNull();
        captured!.CoursePlanId.Should().Be(p2.Id);
        captured.AccessExpiresOn.Should().NotBeNull();
        captured.DomainEvents.OfType<AlphaZero.Modules.Courses.Domain.Events.EnrollmentCreatedDomainEvent>()
            .Should().ContainSingle(ev => ev.CoursePlanPrincipalId == p2Principal);
    }

    [Fact]
    public async Task Handle_Should_RejectSoftDeletedPlanPrincipal_WithoutPersistingEnrollment()
    {
        var tenantId = Guid.NewGuid();
        _tenantProvider.GetTenant().Returns(tenantId);
        var course = BuildCourse();
        var planPrincipalId = Guid.NewGuid();
        course.AddPlan("Standard", planPrincipalId).IsError.Should().BeFalse();
        SetupCourseQuery(course.Id, course);
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);
        _principalLookupService.GetPrincipalStatusAsync(planPrincipalId, tenantId, Arg.Any<CancellationToken>())
            .Returns(new PrincipalStatusResult(planPrincipalId, Exists: true, IsDeleted: true, tenantId));

        var result = await _handler.Handle(new EnrollInCourseCommand(Guid.NewGuid(), course.Id), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Principal.Deleted");
        _enrollmentRepository.DidNotReceive().Add(Arg.Any<Enrollment>());
    }
}

public class DeactivateEnrollmentCommandHandlerTests
{
    private readonly IEnrollmentRepository _enrollmentRepository;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPublisher _publisher;
    private readonly EnrollmentStatusTransitionService _transitionService;
    private readonly ILogger<DeactivateEnrollmentCommandHandler> _logger;
    private readonly DeactivateEnrollmentCommandHandler _handler;

    public DeactivateEnrollmentCommandHandlerTests()
    {
        _enrollmentRepository = Substitute.For<IEnrollmentRepository>();
        _authorizationContextProvider = Substitute.For<IAuthorizationContextProvider>();
        _authorizationContextProvider.Get(Arg.Any<CancellationToken>()).Returns(Error.Unauthorized());
        _publisher = Substitute.For<IPublisher>();
        var transitionLogger = Substitute.For<ILogger<EnrollmentStatusTransitionService>>();
        _transitionService = new EnrollmentStatusTransitionService(_publisher, _enrollmentRepository, transitionLogger);
        _logger = Substitute.For<ILogger<DeactivateEnrollmentCommandHandler>>();
        _handler = new DeactivateEnrollmentCommandHandler(_enrollmentRepository, _authorizationContextProvider, _transitionService, _logger);
    }

    [Fact]
    public async Task Handle_Should_Fail_WhenEnrollmentNotFound()
    {
        // Arrange
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);
        var command = new DeactivateEnrollmentCommand(Guid.NewGuid(), Guid.NewGuid());

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        using (new AssertionScope())
        {
            result.IsError.Should().BeTrue();
            result.FirstError.Type.Should().Be(ErrorType.NotFound);
            result.FirstError.Code.Should().Be("Enrollment.NotFound");
        }
    }

    [Fact]
    public async Task Handle_Should_Deactivate_WhenEnrollmentIsActive()
    {
        // Arrange
        var enrollment = Enrollment.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()).Value;
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(enrollment);
        var command = new DeactivateEnrollmentCommand(enrollment.StudentId, enrollment.CourseId);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        using (new AssertionScope())
        {
            result.IsError.Should().BeFalse();
            enrollment.Status.Should().Be(EnrollmentStatus.Inactive);
        }
        _enrollmentRepository.Received(1).Update(enrollment);
    }

    [Fact]
    public async Task Handle_Should_TolerateAlreadyInactiveEnrollment()
    {
        // Arrange
        var enrollment = Enrollment.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()).Value;
        enrollment.Deactivate(); // already inactive
        _enrollmentRepository.GetFirst(Arg.Any<System.Linq.Expressions.Expression<Func<Enrollment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(enrollment);
        var command = new DeactivateEnrollmentCommand(enrollment.StudentId, enrollment.CourseId);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        using (new AssertionScope())
        {
            result.IsError.Should().BeFalse();
            enrollment.Status.Should().Be(EnrollmentStatus.Inactive);
        }
    }
}
