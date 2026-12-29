using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Suspend;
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

public class SuspendEnrollmentCommandHandlerTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid ActorId = Guid.NewGuid();

    private readonly IEnrollmentRepository _repository = Substitute.For<IEnrollmentRepository>();
    private readonly IAuthorizationContextProvider _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly IPolicyEvaluatorService _policyEvaluator = Substitute.For<IPolicyEvaluatorService>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IPublisher _publisher = Substitute.For<IPublisher>();
    private readonly SuspendEnrollmentCommandHandler _handler;

    public SuspendEnrollmentCommandHandlerTests()
    {
        _tenantProvider.GetTenant().Returns(TenantId);
        ActAs(ActorId, TenantId);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Task.FromResult<ErrorOr<Success>>(Result.Success));

        var resourceAuth = new ResourceAuthorizationService(_authContextProvider, _policyEvaluator);
        var transitionService = new EnrollmentStatusTransitionService(_publisher, _repository, Substitute.For<ILogger<EnrollmentStatusTransitionService>>());
        _handler = new SuspendEnrollmentCommandHandler(
            _repository,
            _authContextProvider,
            resourceAuth,
            _tenantProvider,
            transitionService,
            Substitute.For<ILogger<SuspendEnrollmentCommandHandler>>());
    }

    private void ActAs(Guid userId, Guid tenantId)
    {
        var context = new PrincipalUserAuthorizationContext
        {
            Id = userId,
            PrincipalId = userId,
            TenantId = tenantId,
            AuthenticationMethod = nameof(AuthenticationMethod.Principal)
        };
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(context);
        _authContextProvider.CurrentAuthorizationContext.Returns(context);
    }

    private static EnrollmentAggregate CreateEnrollment(Guid? tenantId = null)
    {
        return EnrollmentAggregate.Create(Guid.NewGuid(), tenantId ?? TenantId, Guid.NewGuid(), Guid.NewGuid()).Value;
    }

    [Fact]
    public async Task Handle_Should_SuspendActiveEnrollment_AndPersist()
    {
        var enrollment = CreateEnrollment();
        _repository.GetByIdAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);

        var result = await _handler.Handle(new SuspendEnrollmentCommand(enrollment.Id, Reason: "billing dispute"), CancellationToken.None);

        result.IsError.Should().BeFalse();
        enrollment.Status.Should().Be(EnrollmentStatus.Suspended);
        _repository.Received(1).Update(enrollment);
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == EnrollmentPermissions.Manage &&
            c.ResourcePath == ResourceArn.ForCourse(TenantId, enrollment.CourseId).ResourcePath));
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenEnrollmentDoesNotExist_AndCallerAuthorized()
    {
        _repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((EnrollmentAggregate?)null);

        var result = await _handler.Handle(new SuspendEnrollmentCommand(Guid.NewGuid(), null), CancellationToken.None);

        result.FirstError.Code.Should().Be("Enrollment.NotFound");
        await _policyEvaluator.Received(1).Authorize(Arg.Is<AuthorizationContext>(c =>
            c.RequiredPermission == EnrollmentPermissions.Manage &&
            c.ResourcePath == ResourceArn.ForTenant(TenantId).ResourcePath));
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WhenEnrollmentDoesNotExist_AndCallerDenied()
    {
        _repository.GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((EnrollmentAggregate?)null);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Task.FromResult<ErrorOr<Success>>(Error.Forbidden()));

        var result = await _handler.Handle(new SuspendEnrollmentCommand(Guid.NewGuid(), null), CancellationToken.None);

        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
        _repository.DidNotReceive().Update(Arg.Any<EnrollmentAggregate>());
    }

    [Fact]
    public async Task Handle_Should_ReturnForbidden_WhenCallerDeniedManageOnCourse()
    {
        var enrollment = CreateEnrollment();
        _repository.GetByIdAsync(enrollment.Id, Arg.Any<CancellationToken>()).Returns(enrollment);
        _policyEvaluator.Authorize(Arg.Any<AuthorizationContext>()).Returns(Task.FromResult<ErrorOr<Success>>(Error.Forbidden()));

        var result = await _handler.Handle(new SuspendEnrollmentCommand(enrollment.Id, "dispute"), CancellationToken.None);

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

        var result = await _handler.Handle(new SuspendEnrollmentCommand(enrollment.Id, "dispute"), CancellationToken.None);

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

        var result = await _handler.Handle(new SuspendEnrollmentCommand(Guid.NewGuid(), null), CancellationToken.None);

        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        await _repository.DidNotReceive().GetByIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
