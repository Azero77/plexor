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

namespace AlphaZero.Modules.Courses.Application.Enrollments.Commands.Suspend;

public record SuspendEnrollmentCommand(Guid EnrollmentId, string? Reason) : ICommand<Success>;

public class SuspendEnrollmentCommandValidator : AbstractValidator<SuspendEnrollmentCommand>
{
    public SuspendEnrollmentCommandValidator()
    {
        RuleFor(x => x.EnrollmentId).NotEmpty();
        RuleFor(x => x.Reason).MaximumLength(512);
    }
}

/// <summary>
/// Support/billing suspension (issue #34 story #3): distinct from deactivation — reversible pause
/// of access while e.g. a billing dispute resolves. Idempotent (already-suspended succeeds).
/// </summary>
public sealed class SuspendEnrollmentCommandHandler(
    IEnrollmentRepository repository,
    IAuthorizationContextProvider authorizationContextProvider,
    ResourceAuthorizationService resourceAuthorizationService,
    ITenantProvider tenantProvider,
    EnrollmentStatusTransitionService enrollmentStatusTransitionService,
    ILogger<SuspendEnrollmentCommandHandler> logger) : IRequestHandler<SuspendEnrollmentCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(SuspendEnrollmentCommand request, CancellationToken cancellationToken)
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

        var result = await enrollmentStatusTransitionService.Suspend(
            enrollment,
            new EnrollmentStatusTransitionService.EnrollmentChangingStatusMetadata(authResult.Value.Id),
            request.Reason,
            cancellationToken);
        if (result.IsError) return result.Errors;

        return Result.Success;
    }
}
