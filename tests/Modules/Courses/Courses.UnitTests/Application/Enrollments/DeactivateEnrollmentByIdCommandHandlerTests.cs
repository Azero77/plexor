using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Deactivate;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Events;
using AlphaZero.Modules.Courses.Domain.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;
using EnrollmentAggregate = AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments.Enrollment;

namespace AlphaZero.Modules.Courses.UnitTests.Application.Enrollments;

public class DeactivateEnrollmentByIdCommandHandlerTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid ActorId = Guid.NewGuid();

    private readonly IEnrollmentRepository _repository = Substitute.For<IEnrollmentRepository>();
    private readonly IAuthorizationContextProvider _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly IPolicyEvaluatorService _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IPublisher _publisher = Substitute.For<IPublisher>();
    private readonly ILogger<DeactivateEnrollmentByIdCommandHandler> _logger = Substitute.For<ILogger<DeactivateEnrollmentByIdCommandHandler>>();
    private readonly DeactivateEnrollmentByIdCommandHandler _handler;

    public DeactivateEnrollmentByIdCommandHandlerTests()
    {
        _tenantProvider.GetTenant().Returns(TenantId);
        var context = new PrincipalUserAuthorizationContext
        {
            Id = ActorId,
            PrincipalId = ActorId,
            TenantId = TenantId,
            AuthenticationMethod = nameof(AuthenticationMethod.Principal),
            RequiredPermission = EnrollmentPermissions.Manage,
            ResourcePath = $"az:course:{TenantId}:courses/course/{Guid.NewGuid()}"
        };
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(context);
        _authContextProvider.CurrentAuthorizationContext.Returns(context);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Task.FromResult<ErrorOr<Success>>(Result.Success));

        var resourceAuth = new ResourceAuthorizationService(_authContextProvider, _policyEvaluator);
        var transitionService = new EnrollmentStatusTransitionService(_publisher, _repository, Substitute.For<ILogger<EnrollmentStatusTransitionService>>());
        _handler = new DeactivateEnrollmentByIdCommandHandler(
            _repository,
            _authContextProvider,
            resourceAuth,
            _tenantProvider,
            _logger,
            transitionService);
    }

    private static EnrollmentAggregate CreateEnrollment(Guid? tenantId = null)
    {
        return EnrollmentAggregate.Create(Guid.NewGuid(), tenantId ?? TenantId, Guid.NewGuid(), Guid.NewGuid()).Value;
    }

    [Fact]
    public async Task Handle_Should_DeactivateActiveEnrollment_AndPersist_WithCallerActorId()
    {
        // Arrange
        var enrollment = CreateEnrollment();
        _repository.GetByIdAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);

        // Act
        var result = await _handler.Handle(new DeactivateEnrollmentByIdCommand(enrollment.Id), CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        enrollment.Status.Should().Be(EnrollmentStatus.Inactive);
        _repository.Received(1).Update(enrollment);
        await _publisher.Received(1).Publish(
            Arg.Is<EnrollmentDeactivatedDomainEvent>(e => e.EnrollmentId == enrollment.Id && e.ActorId == ActorId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_BeIdempotent_WhenAlreadyInactive()
    {
        // Arrange
        var enrollment = CreateEnrollment();
        enrollment.Deactivate();
        _repository.GetByIdAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);

        // Act
        var result = await _handler.Handle(new DeactivateEnrollmentByIdCommand(enrollment.Id), CancellationToken.None);

        // Assert: success, and a second write is not queued
        result.IsError.Should().BeFalse();
        enrollment.Status.Should().Be(EnrollmentStatus.Inactive);
        _repository.DidNotReceive().Update(Arg.Any<EnrollmentAggregate>());
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenEnrollmentDoesNotExist()
    {
        // Arrange
        _repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((EnrollmentAggregate?)null);

        // Act
        var result = await _handler.Handle(new DeactivateEnrollmentByIdCommand(Guid.NewGuid()), CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Enrollment.NotFound");
    }

    [Fact]
    public async Task Handle_Should_RetainProgressBits_WhenDeactivating()
    {
        // Arrange: a student who had completed an item keeps that earned slot
        var enrollment = CreateEnrollment();

        // Course mask: 3 allocated positions, 3 active (bit 1 among them).
        var courseMask = new System.Collections.BitArray(3, false);
        for (var i = 0; i < 3; i++) courseMask[i] = true;

        enrollment.CompleteItem(1, courseMask);
        _repository.GetByIdAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);

        // Act
        await _handler.Handle(new DeactivateEnrollmentByIdCommand(enrollment.Id), CancellationToken.None);

        // Assert
        enrollment.Status.Should().Be(EnrollmentStatus.Inactive);
        enrollment.Progress.IsComplete(1).Should().BeTrue();
        ProgressCalculation.CompletionPercentage(enrollment.Progress.Bitmask, courseMask).Should().BeApproximately(33.33, 0.01);
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WhenEnrollmentDoesNotExist_AndCallerDenied()
    {
        _repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((EnrollmentAggregate?)null);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Task.FromResult<ErrorOr<Success>>(Error.Forbidden()));

        var result = await _handler.Handle(new DeactivateEnrollmentByIdCommand(Guid.NewGuid()), CancellationToken.None);

        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        _repository.DidNotReceive().Update(Arg.Any<EnrollmentAggregate>());
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WhenCallerDeniedManageOnCourse()
    {
        var enrollment = CreateEnrollment();
        _repository.GetByIdAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Task.FromResult<ErrorOr<Success>>(Error.Forbidden()));

        var result = await _handler.Handle(new DeactivateEnrollmentByIdCommand(enrollment.Id), CancellationToken.None);

        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        enrollment.Status.Should().Be(EnrollmentStatus.Active);
        _repository.DidNotReceive().Update(Arg.Any<EnrollmentAggregate>());
        await _publisher.DidNotReceive().Publish(Arg.Any<INotification>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WhenEnrollmentBelongsToDifferentTenant()
    {
        var enrollment = CreateEnrollment(tenantId: Guid.NewGuid());
        _repository.GetByIdAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);

        var result = await _handler.Handle(new DeactivateEnrollmentByIdCommand(enrollment.Id), CancellationToken.None);

        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        enrollment.Status.Should().Be(EnrollmentStatus.Active);
        _repository.DidNotReceive().Update(Arg.Any<EnrollmentAggregate>());
        await _publisher.DidNotReceive().Publish(Arg.Any<INotification>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Handle_Should_ReturnUnauthorized_WhenCallerUnauthenticated()
    {
        _authContextProvider.Get(Arg.Any<CancellationToken>())
            .Returns(Error.Unauthorized("Auth.Unauthenticated", "Authentication required."));

        var result = await _handler.Handle(new DeactivateEnrollmentByIdCommand(Guid.NewGuid()), CancellationToken.None);

        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        await _repository.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
