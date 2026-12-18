using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Deactivate;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Infrastructure.Consumers.Saga;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure.Consumers.Saga;

public class RevokeEnrollmentFromSagaConsumerTests
{
    private readonly Mock<ICoursesModule> _coursesModuleMock = new();
    private readonly Mock<IEnrollmentRepository> _enrollmentRepositoryMock = new();
    private readonly Mock<ICourseRepository> _courseRepositoryMock = new();
    private readonly Mock<ILogger<RevokeEnrollmentFromSagaConsumer>> _loggerMock = new();
    private readonly Mock<ConsumeContext<RevokeEnrollmentFromSagaCommand>> _contextMock = new();
    private readonly RevokeEnrollmentFromSagaConsumer _consumer;

    public RevokeEnrollmentFromSagaConsumerTests()
    {
        _consumer = new RevokeEnrollmentFromSagaConsumer(
            _coursesModuleMock.Object,
            _enrollmentRepositoryMock.Object,
            _courseRepositoryMock.Object,
            _loggerMock.Object);
    }

    private RevokeEnrollmentFromSagaCommand NewCommand() =>
        new(CorrelationId: Guid.NewGuid(), UserId: Guid.NewGuid(), CourseId: Guid.NewGuid());

    private void SetupCourse(Course? course)
    {
        var builder = new Mock<ICourseQueryBuilder>();
        builder.Setup(b => b.IgnoreQueryFilters()).Returns(builder.Object);
        builder.Setup(b => b.WithPlans(It.IsAny<bool>())).Returns(builder.Object);
        builder.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(course);
        _courseRepositoryMock.Setup(r => r.Query(It.IsAny<Guid>())).Returns(builder.Object);
    }

    [Fact]
    public async Task Consume_Should_PublishRevokedEventWithPlanPrincipal_WhenDeactivateCommandSucceeds()
    {
        var command = NewCommand();
        var tenantId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var course = Course.Create(command.CourseId, tenantId, "Course", null, Guid.NewGuid()).Value;
        var plan = course.AddPlan("Standard", principalId).Value;
        var enrollment = Enrollment.Create(Guid.NewGuid(), tenantId, command.UserId, command.CourseId, coursePlanId: plan.Id).Value;

        _contextMock.Setup(x => x.Message).Returns(command);
        _coursesModuleMock
            .Setup(x => x.Send(It.IsAny<DeactivateEnrollmentCommand>(), It.IsAny<AuthorizationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ErrorOr.Result.Success);
        _enrollmentRepositoryMock
            .Setup(r => r.GetByStudentAndCourseAsync(command.UserId, command.CourseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(enrollment);
        SetupCourse(course);

        await _consumer.Consume(_contextMock.Object);

        _contextMock.Verify(x => x.Publish(
            It.Is<EnrollmentRevokedFromSagaEvent>(e => e.CorrelationId == command.CorrelationId && e.PrincipalId == principalId),
            It.IsAny<CancellationToken>()), Times.Once);
        _contextMock.Verify(x => x.Publish(It.IsAny<EnrollmentRevocationFailedEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Consume_Should_ResolvePrincipalFromSoftRemovedPlan()
    {
        var command = NewCommand();
        var tenantId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var course = Course.Create(command.CourseId, tenantId, "Course", null, Guid.NewGuid()).Value;
        var plan = course.AddPlan("Legacy Plan", principalId).Value;
        course.RemovePlan(plan.Id).IsError.Should().BeFalse();
        var enrollment = Enrollment.Create(Guid.NewGuid(), tenantId, command.UserId, command.CourseId, coursePlanId: plan.Id).Value;

        _contextMock.Setup(x => x.Message).Returns(command);
        _coursesModuleMock
            .Setup(x => x.Send(It.IsAny<DeactivateEnrollmentCommand>(), It.IsAny<AuthorizationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ErrorOr.Result.Success);
        _enrollmentRepositoryMock
            .Setup(r => r.GetByStudentAndCourseAsync(command.UserId, command.CourseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(enrollment);
        SetupCourse(course);

        await _consumer.Consume(_contextMock.Object);

        _contextMock.Verify(x => x.Publish(
            It.Is<EnrollmentRevokedFromSagaEvent>(e => e.CorrelationId == command.CorrelationId && e.PrincipalId == principalId),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Consume_Should_PublishRevokedEventWithNullPrincipal_WhenEnrollmentHasNoPlan()
    {
        var command = NewCommand();
        var enrollment = Enrollment.Create(Guid.NewGuid(), Guid.NewGuid(), command.UserId, command.CourseId, coursePlanId: null).Value;

        _contextMock.Setup(x => x.Message).Returns(command);
        _coursesModuleMock
            .Setup(x => x.Send(It.IsAny<DeactivateEnrollmentCommand>(), It.IsAny<AuthorizationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ErrorOr.Result.Success);
        _enrollmentRepositoryMock
            .Setup(r => r.GetByStudentAndCourseAsync(command.UserId, command.CourseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(enrollment);

        await _consumer.Consume(_contextMock.Object);

        _contextMock.Verify(x => x.Publish(
            It.Is<EnrollmentRevokedFromSagaEvent>(e => e.CorrelationId == command.CorrelationId && e.PrincipalId == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Consume_Should_PublishRevocationFailedEvent_WhenGuardsBlockTheMove()
    {
        var command = NewCommand();
        _contextMock.Setup(x => x.Message).Returns(command);
        _coursesModuleMock
            .Setup(x => x.Send(It.IsAny<DeactivateEnrollmentCommand>(), It.IsAny<AuthorizationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ErrorOr.Error.Conflict("Enrollment.InvalidTransition", "blocked"));

        await _consumer.Consume(_contextMock.Object);

        _contextMock.Verify(x => x.Publish(It.Is<EnrollmentRevocationFailedEvent>(e => e.CorrelationId == command.CorrelationId), It.IsAny<CancellationToken>()), Times.Once);
        _contextMock.Verify(x => x.Publish(It.IsAny<EnrollmentRevokedFromSagaEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Consume_Should_PublishRevokedEventWithNullPrincipal_WhenEnrollmentNotFound()
    {
        var command = NewCommand();
        _contextMock.Setup(x => x.Message).Returns(command);
        _coursesModuleMock
            .Setup(x => x.Send(It.IsAny<DeactivateEnrollmentCommand>(), It.IsAny<AuthorizationContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ErrorOr.Error.NotFound("Enrollment.NotFound", "not found"));

        await _consumer.Consume(_contextMock.Object);

        _contextMock.Verify(x => x.Publish(
            It.Is<EnrollmentRevokedFromSagaEvent>(e => e.CorrelationId == command.CorrelationId && e.PrincipalId == null),
            It.IsAny<CancellationToken>()), Times.Once);
        _contextMock.Verify(x => x.Publish(It.IsAny<EnrollmentRevocationFailedEvent>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
