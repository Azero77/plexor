using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Security;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Playback;

public sealed record IssuePreviewPlaybackTicketCommand(
    Guid CourseId,
    Guid ResourceId) : ICommand<IssuePlaybackTicketResult>;

public sealed class IssuePreviewPlaybackTicketCommandValidator : AbstractValidator<IssuePreviewPlaybackTicketCommand>
{
    public IssuePreviewPlaybackTicketCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.ResourceId).NotEmpty();
    }
}

public sealed class IssuePreviewPlaybackTicketCommandHandler(
    ICourseResourceQueryService courseResourceQueryService,
    IPlaybackTicketSigner ticketSigner,
    ITenantProvider tenantProvider,
    IDeviceProvider deviceProvider)
    : IRequestHandler<IssuePreviewPlaybackTicketCommand, ErrorOr<IssuePlaybackTicketResult>>
{
    public async Task<ErrorOr<IssuePlaybackTicketResult>> Handle(
        IssuePreviewPlaybackTicketCommand request,
        CancellationToken cancellationToken)
    {
        var tenantId = tenantProvider.GetTenant();
        if (!tenantId.HasValue || tenantId.Value == Guid.Empty)
            return Error.Forbidden("Tenant.Required", "Tenant context is required.");

        var info = await courseResourceQueryService.GetResourceAuthorizationInfoAsync(
            tenantId.Value, request.CourseId, request.ResourceId, cancellationToken);
        if (info is null)
            return Error.NotFound("CurriculumResource.NotFound", "Curriculum resource not found in course.");

        if (info.CourseStatus != CourseStatus.Published)
            return Error.Forbidden("Course.NotPublished", "Preview playback is only available for published courses.");

        if (!info.IsPreview)
            return Error.Forbidden("CurriculumResource.NotPreview", "Resource is not marked as a public preview.");

        if (info.ResourceType != ResourceType.Video)
            return Error.Validation("CurriculumItem.NoVideo", "Preview playback ticket is only supported for video resources.");

        if (info.CourseAssetTenantId != tenantId.Value || info.CourseAssetCourseId != request.CourseId)
            return Error.Forbidden("CourseAsset.WrongCourse", "Asset does not belong to this course.");

        if (info.CourseAssetState != CourseAssetState.Available)
            return Error.Conflict("CourseAsset.NotAvailable", "Course asset is not available for playback.");

        var externalVideoId = info.ExternalResourceId;
        if (externalVideoId == Guid.Empty)
            return Error.NotFound("CurriculumResource.NotFound", "Video resource identifier is invalid.");

        // Guid.Empty identifies anonymous preview tickets per #159 / ADR-0020.
        var ticket = ticketSigner.GenerateTicket(
            tenantId.Value,
            Guid.Empty,
            externalVideoId,
            TimeSpan.FromSeconds(IssueLearnPlaybackTicketCommandHandler.TicketTtlSeconds),
            deviceProvider.GetDeviceId());

        return new IssuePlaybackTicketResult(
            ticket,
            externalVideoId,
            IssueLearnPlaybackTicketCommandHandler.TicketTtlSeconds);
    }
}
