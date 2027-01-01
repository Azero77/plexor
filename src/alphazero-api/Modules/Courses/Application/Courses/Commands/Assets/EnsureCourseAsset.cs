using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;

public record EnsureCourseAssetCommand(
    Guid TenantId,
    Guid CourseId,
    ResourceArn ResourceArn,
    string Title,
    bool MarkAvailable = false,
    // Video metadata
    TimeSpan? Duration = null,
    string? RelativeUrl = null,
    string? ThumbnailUrl = null,
    // Document metadata
    string? FileName = null,
    string? ContentType = null,
    long FileSizeBytes = 0,
    // Assessment metadata
    int QuestionsNumber = 0,
    AssessmentType AssessmentType = AssessmentType.Practice
) : ICommand<Guid>;

public class EnsureCourseAssetCommandValidator : AbstractValidator<EnsureCourseAssetCommand>
{
    public EnsureCourseAssetCommandValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.ResourceArn).NotNull();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(256);
        When(x => string.Equals(x.ResourceArn?.Service, "document", StringComparison.OrdinalIgnoreCase), () =>
        {
            RuleFor(x => x.FileName).NotEmpty().MaximumLength(256);
        });
    }
}

public sealed class EnsureCourseAssetCommandHandler
    : IRequestHandler<EnsureCourseAssetCommand, ErrorOr<Guid>>
{
    private readonly IRepository<CourseAsset> _assetRepository;

    public EnsureCourseAssetCommandHandler(IRepository<CourseAsset> assetRepository)
        => _assetRepository = assetRepository;

    public Task<ErrorOr<Guid>> Handle(EnsureCourseAssetCommand request, CancellationToken ct)
        => EnsureAsync(_assetRepository, request, ct);

    internal static async Task<ErrorOr<Guid>> EnsureAsync(
        IRepository<CourseAsset> assetRepository,
        EnsureCourseAssetCommand request,
        CancellationToken ct)
    {
        // Idempotent on (TenantId, CourseId, ResourceArn) so the same resource can be reused across courses.
        var existing = await assetRepository.GetFirst(
            a => a.TenantId == request.TenantId
                 && a.CourseId == request.CourseId
                 && a.ResourceArn.Equals(request.ResourceArn),
            ct);
        if (existing is not null)
            return existing.Id;

        CourseAsset asset;
        switch (request.ResourceArn.Service.ToLowerInvariant())
        {
            case "video":
            {
                var createResult = VideoCourseAsset.Create(
                    Guid.NewGuid(),
                    request.TenantId,
                    request.ResourceArn,
                    request.Title,
                    request.CourseId);
                if (createResult.IsError) return createResult.Errors;

                var videoAsset = createResult.Value;
                if (request.Duration is not null || request.RelativeUrl is not null || request.ThumbnailUrl is not null)
                    videoAsset.UpdateStreamingInfo(request.Duration ?? TimeSpan.Zero, request.RelativeUrl, request.ThumbnailUrl);

                asset = videoAsset;
                break;
            }
            case "document":
            {
                var createResult = DocumentCourseAsset.Create(
                    Guid.NewGuid(),
                    request.TenantId,
                    request.ResourceArn,
                    request.Title,
                    request.CourseId,
                    request.FileName ?? string.Empty,
                    request.FileSizeBytes,
                    request.ContentType ?? string.Empty);
                if (createResult.IsError) return createResult.Errors;

                asset = createResult.Value;
                break;
            }
            case "assessment":
            {
                var createResult = AssessmentCourseAsset.Create(
                    Guid.NewGuid(),
                    request.TenantId,
                    request.ResourceArn,
                    request.Title,
                    request.CourseId,
                    request.QuestionsNumber,
                    request.AssessmentType);
                if (createResult.IsError) return createResult.Errors;

                asset = createResult.Value;
                break;
            }
            default:
                return Error.Validation(
                    "CourseAsset.UnsupportedService",
                    $"Resource ARN service '{request.ResourceArn.Service}' is not supported for course pool registration.");
        }

        if (request.MarkAvailable)
        {
            var markResult = asset.MarkAvailable();
            if (markResult.IsError) return markResult.Errors;
        }

        assetRepository.Add(asset);
        return asset.Id;
    }
}
