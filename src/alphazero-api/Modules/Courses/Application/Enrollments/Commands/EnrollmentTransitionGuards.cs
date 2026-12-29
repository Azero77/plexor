using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Enrollments.Commands.Deactivate;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Commands;

/// <summary>
/// Story #10 actor guard (rework plan §3.5/§4 step 4): runs at the very front of the MediatR
/// pipeline for the saga-keyed deactivation command BEFORE the aggregate is loaded, admitting
/// only the Payments revocation saga or an access-controlled endpoint call.
/// The id-keyed Suspend/Reactivate/DeactivateById handlers enforce real IAM authorization
/// directly via <see cref="ResourceAuthorizationService"/>.
/// </summary>
public abstract class EnrollmentTransitionGuardBase<TRequest> : IPreRequestHandler<TRequest>
    where TRequest : ICommand<Success>
{
    public Task<ErrorOr<Success>> PreHandle(TRequest request, AuthorizationContext? context, CancellationToken cancellationToken)
        => Task.FromResult(EnrollmentTransitionActor.EnsureCanFire(context));
}

/// <summary>Saga-keyed deactivation (revocation surface) — allowed ONLY for the claimed saga.</summary>
public sealed class DeactivateEnrollmentActorGuard : EnrollmentTransitionGuardBase<DeactivateEnrollmentCommand>;
