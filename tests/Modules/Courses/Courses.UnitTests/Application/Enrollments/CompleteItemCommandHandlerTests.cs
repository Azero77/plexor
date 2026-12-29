using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.CompleteItem;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Events;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using CourseAggregate = AlphaZero.Modules.Courses.Domain.Aggregates.Courses.Course;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Enrollments;

public class CompleteItemCommandHandlerTests
{
    private static readonly Guid TenantId = Guid.NewGuid();

    private readonly IEnrollmentRepository _enrollmentRepository = Substitute.For<IEnrollmentRepository>();
    private readonly ICourseRepository _courseRepository = Substitute.For<ICourseRepository>();
    private readonly IAuthorizationContextProvider _authorizationContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly IPolicyEvaluatorService _policyEvaluatorService = Substitute.For<IPolicyEvaluatorService>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly ILogger<CompleteItemCommandHandler> _logger = Substitute.For<ILogger<CompleteItemCommandHandler>>();
    private readonly CompleteItemCommandHandler _handler;

    public CompleteItemCommandHandlerTests()
    {
        _tenantProvider.GetTenant().Returns(TenantId);
        var resourceAuth = new ResourceAuthorizationService(_authorizationContextProvider, _policyEvaluatorService);
        _handler = new CompleteItemCommandHandler(
            _enrollmentRepository,
            _courseRepository,
            _authorizationContextProvider,
            resourceAuth,
            _tenantProvider,
            _logger);
    }

    private void ActAs(Guid userId, string authMethod)
    {
        var ctx = new AuthorizationContext
        {
            Id = userId,
            AuthenticationMethod = authMethod,
            TenantId = TenantId
        };
        _authorizationContextProvider.Get(Arg.Any<CancellationToken>()).Returns(ctx);
    }

    /// <summary>
    /// Seeds a course whose ActiveItemsBitmask reflects the (not-dispatched) mask handler
    /// translation: bits in <paramref name="activeBits"/> are activated for real items.
    /// </summary>
    private static CourseAggregate CreateCourseWithActiveBits(int bits, params int[] activeBits)
    {
        var course = CourseAggregate.Create(Guid.NewGuid(), TenantId, "Fluent 101", null, Guid.NewGuid()).Value;
        course.AddSection("S1");
        var section = course.Sections.First();

        var mask = new System.Collections.BitArray(bits, false);
        foreach (var bit in activeBits) mask[bit] = true;

        for (var i = 0; i < bits; i++)
        {
            var item = course.AddItem(section.Id, $"Item {i}", ResourceType.Video).Value;
            if (mask[item.BitIndex]) course.ActivateCurriculumBit(item.BitIndex);
        }

        return course;
    }

    private void RegisterEnrollmentFor(CourseAggregate course, out Enrollment enrollment)
    {
        enrollment = Enrollment.Create(Guid.NewGuid(), TenantId, Guid.NewGuid(), course.Id).Value;
        _enrollmentRepository.GetByIdForUpdateAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);
        _courseRepository.GetById(course.Id, Arg.Any<CancellationToken>()).Returns(course);
        ActAs(enrollment.StudentId, nameof(AuthenticationMethod.TenantUser));
    }

    [Fact]
    public async Task Handle_Should_Fail_WhenEnrollmentIsSuspended()
    {
        // Arrange
        var course = CreateCourseWithActiveBits(5, 0, 1, 2, 3, 4);
        RegisterEnrollmentFor(course, out var enrollment);
        enrollment.Deactivate(); // Status = Inactive

        var command = new CompleteItemCommand(enrollment.Id, 0);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Enrollment.Status");
    }

    [Fact]
    public async Task Handle_Should_Succeed_WhenEnrollmentIsActive_AndItemExists()
    {
        // Arrange
        var course = CreateCourseWithActiveBits(5, 0, 1, 2, 3, 4);
        RegisterEnrollmentFor(course, out var enrollment);

        var command = new CompleteItemCommand(enrollment.Id, 0);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        enrollment.Progress.IsComplete(0).Should().BeTrue();
        enrollment.Progress.Bitmask.Length.Should().Be(1); // lazily grown to the completed position
    }

    [Fact]
    public async Task Handle_Should_RejectCompletingDeactivatedItem()
    {
        // Arrange: position 1 was allocated but got deactivated (item deleted)
        var course = CreateCourseWithActiveBits(3, 0, 2);
        RegisterEnrollmentFor(course, out var enrollment);

        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 1), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Progress.ItemInactive");
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenEnrollmentIsMissing()
    {
        // Arrange
        ActAs(Guid.NewGuid(), nameof(AuthenticationMethod.TenantUser));
        _enrollmentRepository.GetByIdForUpdateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns((Enrollment?)null);

        var result = await _handler.Handle(new CompleteItemCommand(Guid.NewGuid(), 0), CancellationToken.None);

        result.FirstError.Code.Should().Be("Enrollment.NotFound");
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenCourseIsMissing()
    {
        // Arrange
        var course = CreateCourseWithActiveBits(3, 0, 1, 2);
        var enrollment = Enrollment.Create(Guid.NewGuid(), TenantId, Guid.NewGuid(), course.Id).Value;
        ActAs(enrollment.StudentId, nameof(AuthenticationMethod.TenantUser));
        _enrollmentRepository.GetByIdForUpdateAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);
        _courseRepository.GetById(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((CourseAggregate?)null);

        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 0), CancellationToken.None);

        result.FirstError.Code.Should().Be("Course.NotFound");
    }

    [Fact]
    public async Task Handle_Should_AcquireRowLock_ViaGetByIdForUpdateAsync()
    {
        // Arrange
        var course = CreateCourseWithActiveBits(3, 0, 1, 2);
        RegisterEnrollmentFor(course, out var enrollment);

        // Act
        await _handler.Handle(new CompleteItemCommand(enrollment.Id, 0), CancellationToken.None);

        // Assert: the handler must use the FOR UPDATE variant, never the plain read
        await _enrollmentRepository.Received(1).GetByIdForUpdateAsync(enrollment.Id, Arg.Any<CancellationToken>());
        await _enrollmentRepository.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_RaiseCompletionEvent_WhenAllActiveItemsComplete()
    {
        // Arrange: 2-item course, complete both
        var course = CreateCourseWithActiveBits(2, 0, 1);
        RegisterEnrollmentFor(course, out var enrollment);

        // Complete bit 0
        enrollment.CompleteItem(0, course.SnapshotActiveItemsBitmask());
        enrollment.PopDomainEvents(); // clear setup events

        // Act: complete the last active item (bit 1)
        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 1), CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        enrollment.CompletedOn.Should().NotBeNull();
        enrollment.DomainEvents.OfType<CourseCompletedDomainEvent>().Should().ContainSingle();
    }

    [Fact]
    public async Task Handle_Should_NotRaiseDuplicateCompletionEvent_WhenAlreadyCompleted()
    {
        // Arrange: course already fully completed (CompletedOn is set)
        var course = CreateCourseWithActiveBits(2, 0, 1);
        RegisterEnrollmentFor(course, out var enrollment);

        enrollment.CompleteItem(0, course.SnapshotActiveItemsBitmask());
        enrollment.CompleteItem(1, course.SnapshotActiveItemsBitmask());
        enrollment.CompletedOn.Should().NotBeNull();
        enrollment.PopDomainEvents(); // clear

        // Act: re-complete bit 0 (idempotent, already set)
        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 0), CancellationToken.None);

        // Assert: no duplicate completion event
        result.IsError.Should().BeFalse();
        enrollment.DomainEvents.OfType<CourseCompletedDomainEvent>().Should().BeEmpty(
            because: "the CompletedOn guard suppresses duplicate completion events");
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WithoutMutation_ForNonOwningStudent()
    {
        var course = CreateCourseWithActiveBits(2, 0, 1);
        RegisterEnrollmentFor(course, out var enrollment);
        ActAs(Guid.NewGuid(), nameof(AuthenticationMethod.TenantUser));
        _policyEvaluatorService.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied"));

        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 0), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        enrollment.Progress.IsComplete(0).Should().BeFalse();
    }

    [Fact]
    public async Task Handle_Should_Succeed_ForAuthorizedStaffWithEnrollmentsComplete()
    {
        var course = CreateCourseWithActiveBits(2, 0, 1);
        RegisterEnrollmentFor(course, out var enrollment);
        ActAs(Guid.NewGuid(), nameof(AuthenticationMethod.Principal));
        var expectedArn = ResourceArn.ForCourse(TenantId, course.Id);
        _policyEvaluatorService.Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == EnrollmentPermissions.Complete
            && c.ResourcePath == expectedArn.ResourcePath
            && c.ResourceType == expectedArn.Service
            && c.ResourceTenantId == expectedArn.TenantIdString))
            .Returns(Result.Success);

        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 0), CancellationToken.None);

        result.IsError.Should().BeFalse();
        enrollment.Progress.IsComplete(0).Should().BeTrue();
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WithoutMutation_ForUnauthorizedStaff()
    {
        var course = CreateCourseWithActiveBits(2, 0, 1);
        RegisterEnrollmentFor(course, out var enrollment);
        ActAs(Guid.NewGuid(), nameof(AuthenticationMethod.Principal));
        _policyEvaluatorService.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied"));

        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 0), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        enrollment.Progress.IsComplete(0).Should().BeFalse();
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WithoutMutation_ForCrossTenantEnrollment()
    {
        var course = CreateCourseWithActiveBits(2, 0, 1);
        RegisterEnrollmentFor(course, out var enrollment);
        _tenantProvider.GetTenant().Returns(Guid.NewGuid());

        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 0), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        enrollment.Progress.IsComplete(0).Should().BeFalse();
    }

    [Fact]
    public async Task Handle_Should_FailClosed_WithoutMutation_WhenAuthContextMissing()
    {
        var course = CreateCourseWithActiveBits(2, 0, 1);
        RegisterEnrollmentFor(course, out var enrollment);
        _authorizationContextProvider.Get(Arg.Any<CancellationToken>())
            .Returns(Error.Unauthorized("Auth.Unauthenticated", "Unauthenticated."));

        var result = await _handler.Handle(new CompleteItemCommand(enrollment.Id, 0), CancellationToken.None);

        result.IsError.Should().BeTrue();
        enrollment.Progress.IsComplete(0).Should().BeFalse();
        await _enrollmentRepository.DidNotReceive().GetByIdForUpdateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
