using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Enroll;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Infrastructure.Consumers.Saga;
using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure.Consumers.Saga;

public class EnrollFromSagaConsumerTests
{
    private readonly Mock<ICoursesModule> _coursesModuleMock;
    private readonly Mock<ICourseRepository> _courseRepositoryMock;
    private readonly Mock<ILogger<EnrollFromSagaConsumer>> _loggerMock;
    private readonly Mock<ConsumeContext<EnrollFromSagaCommand>> _contextMock;
    private readonly EnrollFromSagaConsumer _consumer;

    public EnrollFromSagaConsumerTests()
    {
        _coursesModuleMock = new Mock<ICoursesModule>();
        _courseRepositoryMock = new Mock<ICourseRepository>();
        _loggerMock = new Mock<ILogger<EnrollFromSagaConsumer>>();
        _contextMock = new Mock<ConsumeContext<EnrollFromSagaCommand>>();

        _consumer = new EnrollFromSagaConsumer(
            _coursesModuleMock.Object,
            _courseRepositoryMock.Object,
            _loggerMock.Object);
    }

    private void SetupQuery(Course? course)
    {
        var builderMock = new Mock<ICourseQueryBuilder>();
        builderMock.Setup(b => b.WithPlans(It.IsAny<bool>())).Returns(builderMock.Object);
        builderMock.Setup(b => b.ExecuteAsync(It.IsAny<CancellationToken>())).ReturnsAsync(course);
        _courseRepositoryMock.Setup(x => x.Query(It.IsAny<Guid>())).Returns(builderMock.Object);
    }

    [Fact]
    public async Task Consume_Should_PublishFailedEvent_WhenCourseNotFound()
    {
        var command = new EnrollFromSagaCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Standard", ResourceArn.ForCourse(Guid.NewGuid(), Guid.NewGuid()));
        _contextMock.Setup(x => x.Message).Returns(command);
        SetupQuery(null);

        await _consumer.Consume(_contextMock.Object);

        _contextMock.Verify(x => x.Publish(It.Is<EnrollmentFailedEvent>(e => e.CorrelationId == command.CorrelationId && e.Reason == "Course not found."), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Consume_Should_PublishFailedEvent_WhenPlanNotFound()
    {
        var courseId = Guid.NewGuid();
        var command = new EnrollFromSagaCommand(Guid.NewGuid(), Guid.NewGuid(), courseId, "Premium", ResourceArn.ForCourse(Guid.NewGuid(), courseId));
        _contextMock.Setup(x => x.Message).Returns(command);

        var course = Course.Create(courseId, Guid.NewGuid(), "Title", null, Guid.NewGuid()).Value;
        course.AddPlan("Standard", Guid.NewGuid());

        SetupQuery(course);

        await _consumer.Consume(_contextMock.Object);

        _contextMock.Verify(x => x.Publish(It.Is<EnrollmentFailedEvent>(e => e.CorrelationId == command.CorrelationId && e.Reason.Contains("Plan 'Premium' not found on Course")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Consume_Should_PublishEnrolledEvent_WhenSuccessful()
    {
        var courseId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var command = new EnrollFromSagaCommand(Guid.NewGuid(), Guid.NewGuid(), courseId, "Standard", ResourceArn.ForCourse(Guid.NewGuid(), courseId));
        _contextMock.Setup(x => x.Message).Returns(command);

        var course = Course.Create(courseId, Guid.NewGuid(), "Title", null, Guid.NewGuid()).Value;
        course.AddPlan("Standard", principalId);

        SetupQuery(course);

        _coursesModuleMock.Setup(x => x.Send(It.IsAny<EnrollInCourseCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        await _consumer.Consume(_contextMock.Object);

        _contextMock.Verify(x => x.Publish(It.Is<EnrolledFromSagaEvent>(e => e.CorrelationId == command.CorrelationId && e.PrincipalId == principalId), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Consume_Should_StampAccessExpiresOn_WhenPlanCarriesAccessWindow()
    {
        var courseId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var command = new EnrollFromSagaCommand(Guid.NewGuid(), Guid.NewGuid(), courseId, "Standard", ResourceArn.ForCourse(Guid.NewGuid(), courseId));
        _contextMock.Setup(x => x.Message).Returns(command);

        var course = Course.Create(courseId, Guid.NewGuid(), "Title", null, Guid.NewGuid()).Value;
        course.AddPlan("Standard", principalId, accessWindowDays: 7).Value.Should().NotBeNull();

        SetupQuery(course);

        _coursesModuleMock
            .Setup(x => x.Send<global::ErrorOr.ErrorOr<Guid>>(It.IsAny<EnrollInCourseCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        await _consumer.Consume(_contextMock.Object);

        _coursesModuleMock.Verify(x => x.Send<global::ErrorOr.ErrorOr<Guid>>(
            It.Is<EnrollInCourseCommand>(c => c.AccessExpiresOn.HasValue && c.AccessExpiresOn.Value >= DateTime.UtcNow.AddDays(6.9)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Consume_Should_CarryPlanPrincipal_WhenPlanCarriesAccessWindow()
    {
        var courseId = Guid.NewGuid();
        var planPrincipalId = Guid.NewGuid();
        var command = new EnrollFromSagaCommand(Guid.NewGuid(), Guid.NewGuid(), courseId, "Standard", ResourceArn.ForCourse(Guid.NewGuid(), courseId));
        _contextMock.Setup(x => x.Message).Returns(command);

        var course = Course.Create(courseId, Guid.NewGuid(), "Title", null, Guid.NewGuid()).Value;
        course.AddPlan("Standard", planPrincipalId, accessWindowDays: 30).Value.Should().NotBeNull();

        SetupQuery(course);

        _coursesModuleMock
            .Setup(x => x.Send<global::ErrorOr.ErrorOr<Guid>>(It.IsAny<EnrollInCourseCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        await _consumer.Consume(_contextMock.Object);

        _coursesModuleMock.Verify(x => x.Send<global::ErrorOr.ErrorOr<Guid>>(
            It.Is<EnrollInCourseCommand>(c => c.CoursePlanPrincipalId == planPrincipalId && c.CoursePlanId == course.Plans.Single().Id),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Consume_Should_CarryPlanPrincipalAndPlanId_WhenPlanIsUnlimited()
    {
        var courseId = Guid.NewGuid();
        var planPrincipalId = Guid.NewGuid();
        var command = new EnrollFromSagaCommand(Guid.NewGuid(), Guid.NewGuid(), courseId, "Standard", ResourceArn.ForCourse(Guid.NewGuid(), courseId));
        _contextMock.Setup(x => x.Message).Returns(command);

        var course = Course.Create(courseId, Guid.NewGuid(), "Title", null, Guid.NewGuid()).Value;
        var plan = course.AddPlan("Standard", planPrincipalId).Value;

        SetupQuery(course);

        _coursesModuleMock
            .Setup(x => x.Send<global::ErrorOr.ErrorOr<Guid>>(It.IsAny<EnrollInCourseCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        await _consumer.Consume(_contextMock.Object);

        _coursesModuleMock.Verify(x => x.Send<global::ErrorOr.ErrorOr<Guid>>(
            It.Is<EnrollInCourseCommand>(c =>
                c.CoursePlanPrincipalId == planPrincipalId &&
                c.CoursePlanId == plan.Id &&
                c.AccessExpiresOn == (DateTime?)null),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
