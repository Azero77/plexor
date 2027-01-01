using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Commands.CompleteItem;

public record CompleteItemCommand(Guid EnrollmentId, int BitIndex) : ICommand<Success>, ITransactionalCommand;

public class CompleteItemCommandValidator : AbstractValidator<CompleteItemCommand>
{
    public CompleteItemCommandValidator()
    {
        RuleFor(x => x.EnrollmentId).NotEmpty();
        RuleFor(x => x.BitIndex).GreaterThanOrEqualTo(0);
    }
}

public sealed class CompleteItemCommandHandler : IRequestHandler<CompleteItemCommand, ErrorOr<Success>>
{
    private readonly IEnrollmentRepository _enrollmentRepository;
    private readonly ICourseRepository _courseRepository;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly ResourceAuthorizationService _resourceAuthorizationService;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<CompleteItemCommandHandler> _logger;

    public CompleteItemCommandHandler(
        IEnrollmentRepository enrollmentRepository,
        ICourseRepository courseRepository,
        IAuthorizationContextProvider authorizationContextProvider,
        ResourceAuthorizationService resourceAuthorizationService,
        ITenantProvider tenantProvider,
        ILogger<CompleteItemCommandHandler> logger)
    {
        _enrollmentRepository = enrollmentRepository;
        _courseRepository = courseRepository;
        _authorizationContextProvider = authorizationContextProvider;
        _resourceAuthorizationService = resourceAuthorizationService;
        _tenantProvider = tenantProvider;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(CompleteItemCommand request, CancellationToken cancellationToken)
    {
        var authResult = _authorizationContextProvider.Get(cancellationToken);
        if (authResult.IsError || authResult.Value is null || string.IsNullOrWhiteSpace(authResult.Value.AuthenticationMethod))
        {
            if (authResult.IsError && authResult.FirstError.Code == "Auth.Unauthenticated")
                return Error.Unauthorized("Auth.Unauthenticated", "Authentication required.");

            return Error.Forbidden("Access.Denied", "Ambient authorization context is required.");
        }

        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
            return Error.Forbidden("Tenant.NotFound", "Tenant context is required.");

        // FOR UPDATE: the row-level exclusive lock serialises concurrent completions on the
        // same enrollment at the database level — no optimistic-concurrency retry needed.
        // The lock is held for the duration of the ambient transaction (~milliseconds).
        var enrollment = await _enrollmentRepository.GetByIdForUpdateAsync(request.EnrollmentId, cancellationToken);
        if (enrollment is null)
            return Error.NotFound("Enrollment.NotFound", "Enrollment not found.");

        if (enrollment.TenantId != tenantId.Value)
            return Error.Forbidden("Access.Denied", "Enrollment does not belong to the active tenant.");

        var caller = authResult.Value;
        var isOwner = string.Equals(caller.AuthenticationMethod, nameof(AuthenticationMethod.TenantUser), StringComparison.OrdinalIgnoreCase)
            && enrollment.StudentId == caller.Id;
        if (!isOwner)
        {
            var evalResult = await _resourceAuthorizationService.AuthorizeAsync(
                EnrollmentPermissions.Complete,
                ResourceArn.ForCourse(tenantId.Value, enrollment.CourseId),
                cancellationToken);
            if (evalResult.IsError)
                return Error.Forbidden("Access.Denied", "Missing ownership or enrollments:Complete permission on parent course.");
        }

        // The Course owns the active-state of curriculum positions: its ActiveItemsBitmask is the
        // validation range (which positions exist), the activity gate (only active items can be
        // completed) and the denominator of the completion percentage. It is passed as a defensive
        // copy — the enrollment never keeps a reference to the course's mask.
        var course = await _courseRepository.GetById(enrollment.CourseId, cancellationToken);
        if (course is null)
            return Error.NotFound("Course.NotFound", "Course not found.");

        var result = enrollment.CompleteItem(request.BitIndex, course.SnapshotActiveItemsBitmask());
        if (result.IsError) return result.Errors;

        // SaveChangesAsync is handled by the UnitOfWorkDecoratorCommandHandler pipeline behaviour.
        _logger.LogInformation("Item at bit index {BitIndex} completed for Enrollment {EnrollmentId}.",
            request.BitIndex, request.EnrollmentId);
        return Result.Success;
    }
}
