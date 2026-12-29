using AlphaZero.Modules.Courses.Application.Enrollments;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Domain.Services;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Commands.Reactivate;

public record ReactivateEnrollmentCommand(Guid EnrollmentId) : ICommand<Success>;

public class ReactivateEnrollmentCommandValidator : AbstractValidator<ReactivateEnrollmentCommand>
{
    public ReactivateEnrollmentCommandValidator()
    {
        RuleFor(x => x.EnrollmentId).NotEmpty();
    }
}

/// <summary>
/// Support/admin reactivation (issue #34 stories #1/#2/#4): moves an Inactive/Expired/Suspended
/// (idempotently: already-Active) enrollment back to Active, preserving earned progress. Mirrors
/// the revocation flow in reverse — a resumed payment/authorization can restore the student.
/// </summary>
public sealed class ReactivateEnrollmentCommandHandler(
    IEnrollmentRepository repository,
    IAuthorizationContextProvider authorizationContextProvider,
    ResourceAuthorizationService resourceAuthorizationService,
    ITenantProvider tenantProvider,
    EnrollmentStatusTransitionService enrollmentStatusTransitionService,
    ILogger<ReactivateEnrollmentCommandHandler> logger) : IRequestHandler<ReactivateEnrollmentCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(ReactivateEnrollmentCommand request, CancellationToken cancellationToken)
    {
        var authResult = authorizationContextProvider.Get(cancellationToken);
        if (authResult.IsError || authResult.Value is null || string.IsNullOrWhiteSpace(authResult.Value.AuthenticationMethod))
        {
            if (authResult.IsError && authResult.FirstError.Code == "Auth.Unauthenticated")
                return Error.Unauthorized("Auth.Unauthenticated", "Authentication required.");

            return Error.Forbidden("Access.Denied", "Ambient authorization context is required.");
        }

        var tenantId = tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return Error.Forbidden("Tenant.NotFound", "Tenant context is required.");

        var enrollment = await repository.GetByIdAsync(request.EnrollmentId, cancellationToken);
        if (enrollment is null)
        {
            var tenantEval = await resourceAuthorizationService.AuthorizeAsync(
                EnrollmentPermissions.Manage,
                ResourceArn.ForTenant(tenantId.Value),
                cancellationToken);
            if (tenantEval.IsError)
                return Error.Forbidden("Access.Denied", "Missing enrollments:Manage permission.");

            return Error.NotFound("Enrollment.NotFound", "Enrollment not found.");
        }

        if (enrollment.TenantId != tenantId.Value)
            return Error.Forbidden("Access.Denied", "Enrollment does not belong to the active tenant.");

        var evalResult = await resourceAuthorizationService.AuthorizeAsync(
            EnrollmentPermissions.Manage,
            ResourceArn.ForCourse(tenantId.Value, enrollment.CourseId),
            cancellationToken);
        if (evalResult.IsError)
            return Error.Forbidden("Access.Denied", "Missing enrollments:Manage permission on parent course.");

        var result = await enrollmentStatusTransitionService.Reactivate(
            enrollment,
            new EnrollmentStatusTransitionService.EnrollmentChangingStatusMetadata(authResult.Value.Id),
            cancellationToken);
        if (result.IsError) return result.Errors;
        return Result.Success;
    }
}
