using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;

public record RegisterCoursePoolAssetCommand(
    Guid CourseId,
    string ResourceArn
) : ICommand<Guid>;

public class RegisterCoursePoolAssetCommandValidator : AbstractValidator<RegisterCoursePoolAssetCommand>
{
    public RegisterCoursePoolAssetCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.ResourceArn)
            .NotEmpty()
            .Must(raw => AlphaZero.Shared.Domain.ResourceArn.TryParse(raw, out _))
            .WithMessage("ResourceArn must be a valid concrete ARN.");
    }
}

public sealed class RegisterCoursePoolAssetCommandHandler
    : IRequestHandler<RegisterCoursePoolAssetCommand, ErrorOr<Guid>>
{
    private readonly IRepository<CourseAsset> _assetRepository;
    private readonly ICourseRepository _courseRepository;
    private readonly IVideoLookupService _videoLookupService;
    private readonly IDocumentLookupService _documentLookupService;
    private readonly IAssessmentLookupService _assessmentLookupService;
    private readonly ITenantProvider _tenantProvider;

    public RegisterCoursePoolAssetCommandHandler(
        IRepository<CourseAsset> assetRepository,
        ICourseRepository courseRepository,
        IVideoLookupService videoLookupService,
        IDocumentLookupService documentLookupService,
        IAssessmentLookupService assessmentLookupService,
        ITenantProvider tenantProvider)
    {
        _assetRepository = assetRepository;
        _courseRepository = courseRepository;
        _videoLookupService = videoLookupService;
        _documentLookupService = documentLookupService;
        _assessmentLookupService = assessmentLookupService;
        _tenantProvider = tenantProvider;
    }

    public async Task<ErrorOr<Guid>> Handle(RegisterCoursePoolAssetCommand request, CancellationToken ct)
    {
        var maybeTenantId = _tenantProvider.GetTenant();
        if (maybeTenantId is not { } tenantId || tenantId == Guid.Empty)
            return Error.Validation("Tenant.Required", "Tenant context is required.");

        var arnResult = ResourceArn.Create(request.ResourceArn);
        if (arnResult.IsError)
            return arnResult.Errors;

        var arn = arnResult.Value;
        if (!string.Equals(arn.TenantIdString, tenantId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            return Error.Forbidden("CourseAsset.InvalidArnTenant", "Asset resource ARN does not belong to this tenant.");

        var resourceId = arn.ExtractResourceId();
        if (resourceId is null || resourceId == Guid.Empty)
            return Error.Validation("CourseAsset.InvalidArn", "Asset resource ARN must contain a valid resource ID.");

        var course = await _courseRepository.GetById(request.CourseId, ct);
        if (course is null || course.TenantId != tenantId)
            return Error.NotFound("Course.NotFound", "Course not found.");

        // Idempotent on (TenantId, CourseId, ResourceArn)
        var existing = await _assetRepository.GetFirst(
            a => a.TenantId == tenantId && a.CourseId == request.CourseId && a.ResourceArn.Equals(arn),
            ct);
        if (existing is not null)
            return existing.Id;

        CourseAsset asset;
        switch (arn.Service.ToLowerInvariant())
        {
            case "video":
            {
                var videoResult = await _videoLookupService.GetVideoMetadataAsync(resourceId.Value, tenantId, ct);
                if (videoResult.IsError) return videoResult.Errors;
                if (!videoResult.Value.Exists)
                    return Error.NotFound("Video.NotFound", $"Video '{resourceId.Value}' was not found.");

                var title = string.IsNullOrWhiteSpace(videoResult.Value.Title)
                    ? $"Video {resourceId.Value:N}"
                    : videoResult.Value.Title;

                var createResult = VideoCourseAsset.Create(Guid.NewGuid(), tenantId, arn, title, request.CourseId);
                if (createResult.IsError) return createResult.Errors;

                var videoAsset = createResult.Value;
                TimeSpan.TryParse(videoResult.Value.Duration, out var duration);
                videoAsset.UpdateStreamingInfo(duration, videoResult.Value.RelativeUrl, thumbnailUrl: null);
                if (string.Equals(videoResult.Value.Status, "Published", StringComparison.OrdinalIgnoreCase))
                    videoAsset.MarkAvailable();

                asset = videoAsset;
                break;
            }
            case "document":
            {
                var docResult = await _documentLookupService.GetDocumentMetadataAsync(resourceId.Value, tenantId, ct);
                if (docResult.IsError) return docResult.Errors;
                if (!docResult.Value.Exists)
                    return Error.NotFound("Document.NotFound", $"Document '{resourceId.Value}' was not found.");

                var title = string.IsNullOrWhiteSpace(docResult.Value.Title)
                    ? $"Document {resourceId.Value:N}"
                    : docResult.Value.Title;
                var ext = string.IsNullOrWhiteSpace(docResult.Value.FileType) ? "bin" : docResult.Value.FileType;
                var fileName = $"{title}.{ext}";

                var createResult = DocumentCourseAsset.Create(
                    Guid.NewGuid(),
                    tenantId,
                    arn,
                    title,
                    request.CourseId,
                    fileName,
                    docResult.Value.FileSizeBytes,
                    ext);
                if (createResult.IsError) return createResult.Errors;

                var docAsset = createResult.Value;
                docAsset.MarkAvailable();
                asset = docAsset;
                break;
            }
            case "assessment":
            {
                var assessmentResult = await _assessmentLookupService.GetAssessmentMetadataAsync(resourceId.Value, tenantId, ct);
                if (assessmentResult.IsError) return assessmentResult.Errors;
                if (!assessmentResult.Value.Exists)
                    return Error.NotFound("Assessment.NotFound", $"Assessment '{resourceId.Value}' was not found.");

                var title = string.IsNullOrWhiteSpace(assessmentResult.Value.Title)
                    ? $"Assessment {resourceId.Value:N}"
                    : assessmentResult.Value.Title;

                var assessmentType = Enum.TryParse<AssessmentType>(assessmentResult.Value.Type, ignoreCase: true, out var parsed)
                    ? parsed
                    : AssessmentType.Practice;

                var createResult = AssessmentCourseAsset.Create(
                    Guid.NewGuid(), tenantId, arn, title, request.CourseId, 0, assessmentType);
                if (createResult.IsError) return createResult.Errors;

                var assessmentAsset = createResult.Value;
                assessmentAsset.MarkAvailable();
                asset = assessmentAsset;
                break;
            }
            default:
                return Error.Validation(
                    "CourseAsset.UnsupportedService",
                    $"Resource ARN service '{arn.Service}' is not supported for course pool registration.");
        }

        _assetRepository.Add(asset);
        return asset.Id;
    }
}
