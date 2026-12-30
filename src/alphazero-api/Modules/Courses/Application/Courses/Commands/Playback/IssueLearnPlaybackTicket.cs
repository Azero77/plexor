using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Playback;

public sealed record IssueLearnPlaybackTicketCommand(
    Guid CourseId,
    Guid ResourceId) : ICommand<IssuePlaybackTicketResult>;

public sealed class IssueLearnPlaybackTicketCommandValidator : AbstractValidator<IssueLearnPlaybackTicketCommand>
{
    public IssueLearnPlaybackTicketCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.ResourceId).NotEmpty();
    }
}

public sealed class IssueLearnPlaybackTicketCommandHandler(
    ICourseResourceQueryService courseResourceQueryService,
    IEnrollmentRepository enrollmentRepository,
    IPolicyEvaluatorService policyEvaluator,
    IPlaybackTicketSigner ticketSigner,
    ITenantProvider tenantProvider,
    IAuthorizationContextProvider authorizationContextProvider,
    IDeviceProvider deviceProvider)
    : IRequestHandler<IssueLearnPlaybackTicketCommand, ErrorOr<IssuePlaybackTicketResult>>
{
    internal const int TicketTtlSeconds = 120;

    public async Task<ErrorOr<IssuePlaybackTicketResult>> Handle(
        IssueLearnPlaybackTicketCommand request,
        CancellationToken cancellationToken)
    {
        var authContext = authorizationContextProvider.Get(cancellationToken);
        if (authContext.IsError || authContext.Value is null || authContext.Value.Id == Guid.Empty)
            return Error.Unauthorized("Identity.Unauthorized", "Authentication is required.");

        var tenantId = tenantProvider.GetTenant();
        if (!tenantId.HasValue || tenantId.Value == Guid.Empty)
            return Error.Forbidden("Tenant.Required", "Tenant context is required.");

        var info = await courseResourceQueryService.GetResourceAuthorizationInfoAsync(
            tenantId.Value, request.CourseId, request.ResourceId, cancellationToken);
        if (info is null)
            return Error.NotFound("CurriculumResource.NotFound", "Curriculum resource not found in course.");

        if (info.ResourceType != ResourceType.Video)
            return Error.Validation("CurriculumItem.NoVideo", "Curriculum resource does not contain a valid video.");

        if (info.CourseAssetTenantId != tenantId.Value || info.CourseAssetCourseId != request.CourseId)
            return Error.Forbidden("CourseAsset.WrongCourse", "Asset does not belong to this course.");

        if (info.CourseAssetState != CourseAssetState.Available)
            return Error.Conflict("CourseAsset.NotAvailable", "Course asset is not available for playback.");

        var externalVideoId = info.ExternalResourceId;
        if (externalVideoId == Guid.Empty)
            return Error.NotFound("CurriculumResource.NotFound", "Video resource identifier is invalid.");

        var enrollment = await enrollmentRepository.GetByStudentAndCourseAsync(
            authContext.Value.Id, request.CourseId, cancellationToken);
        if (enrollment is null)
            return Error.Forbidden("Enrollment.Required", "An active enrollment is required to obtain a playback ticket.");

        if (enrollment.Status == EnrollmentStatus.Suspended)
            return Error.Conflict("Enrollment.Suspended", "Enrollment is suspended.");

        if (enrollment.Status == EnrollmentStatus.Expired)
            return Error.Conflict("Enrollment.Expired", "Enrollment has expired.");

        if (enrollment.Status != EnrollmentStatus.Active)
            return Error.Conflict("Enrollment.NotActive",
                $"Enrollment is in state '{enrollment.Status}' and cannot receive a playback ticket.");

        if (enrollment.AccessExpiresOn.HasValue && DateTime.UtcNow >= enrollment.AccessExpiresOn.Value)
            return Error.Conflict("Enrollment.AccessWindowElapsed",
                "The access window for this enrollment has elapsed.");

        var lessonArn = ResourceArn.ForLesson(tenantId.Value, request.CourseId, info.SectionId, info.CurriculumItemId);
        var authDecision = await policyEvaluator.Authorize(
            authContext.Value.ForResource(CoursesPermissions.View, lessonArn));
        if (authDecision.IsError)
            return authDecision.Errors;

        var ticket = ticketSigner.GenerateTicket(
            tenantId.Value,
            authContext.Value.Id,
            externalVideoId,
            TimeSpan.FromSeconds(TicketTtlSeconds),
            deviceProvider.GetDeviceId());

        return new IssuePlaybackTicketResult(ticket, externalVideoId, TicketTtlSeconds);
    }
}
