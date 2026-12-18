using AlphaZero.Modules.Courses.Application.Enrollments.Commands.GrantCourseAccess;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Services;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Commands.ProvisionAccessCode;

/// <summary>
/// Library-facing Access Code shape. Retained so existing callers keep their vocabulary;
/// the behavior lives once in the shared, source-aware grant handler.
/// </summary>
public record ProvisionAccessCodeCommand(
    Guid AccessCodeId,
    Guid RedeemingUserId,
    ResourceArn? TargetResourceArn,
    Guid TenantId,
    JsonDocument? Metadata = null) : ICommand<Success>, ITransactionalCommand;

public class ProvisionAccessCodeCommandValidator : AbstractValidator<ProvisionAccessCodeCommand>
{
    public ProvisionAccessCodeCommandValidator()
    {
        RuleFor(x => x.AccessCodeId).NotEmpty();
        RuleFor(x => x.RedeemingUserId).NotEmpty();
        RuleFor(x => x.TenantId).NotEmpty();
    }
}

public sealed class ProvisionAccessCodeCommandHandler(
    ICourseRepository courseRepository,
    IEnrollmentRepository enrollmentRepository,
    IFailedProvisioningRecordRepository failedProvisioningRepository,
    CoursePlanSelector planSelector,
    ISender mediator,
    ILogger<GrantCourseAccessCommandHandler> logger)
    : GrantCourseAccessProcessor(
        courseRepository, enrollmentRepository,
        failedProvisioningRepository, planSelector, mediator, logger),
      IRequestHandler<ProvisionAccessCodeCommand, ErrorOr<Success>>
{
    public Task<ErrorOr<Success>> Handle(ProvisionAccessCodeCommand request, CancellationToken cancellationToken) =>
        Handle(new GrantCourseAccessCommand(
            request.AccessCodeId,
            CourseAccessSourceType.AccessCode,
            request.RedeemingUserId,
            request.TenantId,
            request.TargetResourceArn?.ToString() ?? string.Empty,
            request.Metadata), cancellationToken);
}
