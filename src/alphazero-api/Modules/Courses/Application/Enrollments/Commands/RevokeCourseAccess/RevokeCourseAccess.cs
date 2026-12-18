using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MassTransit;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Application.Enrollments.Commands.RevokeCourseAccess;

/// <summary>
/// Courses-owned source-aware access revocation. Cause facts are carried verbatim from the
/// origin (Library void or Payments Refund/Dispute) into the revocation saga. The command is
/// the single entry point: source events are mapped to it by thin consumers, and the saga
/// starts from it. Redelivery is a successful no-op through cause-based saga correlation.
/// </summary>
public record RevokeCourseAccessCommand(
    Guid SourceId,
    string SourceType,
    Guid UserId,
    Guid TenantId,
    string TargetResourceArn,
    AccessRevocationCause Cause) : ICommand<Success>, ITransactionalCommand;

public class RevokeCourseAccessCommandValidator : AbstractValidator<RevokeCourseAccessCommand>
{
    public RevokeCourseAccessCommandValidator()
    {
        RuleFor(x => x.SourceId).NotEmpty();
        RuleFor(x => x.SourceType).NotEmpty();
        RuleFor(x => x.UserId).NotEmpty();
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.Cause).NotNull();
        RuleFor(x => x.Cause.AuditReference).NotEmpty();
    }
}

public sealed class RevokeCourseAccessCommandHandler(
    IPublishEndpoint publishEndpoint,
    ILogger<RevokeCourseAccessCommandHandler> logger) : IRequestHandler<RevokeCourseAccessCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(RevokeCourseAccessCommand request, CancellationToken cancellationToken)
    {
        // Correlation is the cause's audit reference (the origin event id for Library), which is
        // stable across redelivery, so a repeated revoke converges on the same saga instance.
        await publishEndpoint.Publish(request, cancellationToken);

        logger.LogInformation(
            "Revocation requested for {SourceType} {SourceId}, User {UserId}, Cause {CauseType}/{CauseId}, Audit {AuditReference}.",
            request.SourceType, request.SourceId, request.UserId,
            request.Cause.CauseType, request.Cause.CauseId, request.Cause.AuditReference);

        return Result.Success;
    }
}
