using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;

public sealed record ValidatedCourseAssetAttachment(CourseAsset Asset, bool? DocumentIsPublic = null);

/// <summary>
/// Shared attach-validation helper enforced across AssignAssetToCurriculum,
/// CreateCourseSectionItem, and UpdateCourseSectionItem (ADR-0020).
/// </summary>
public interface ICourseAssetAttachValidator
{
    Task<ErrorOr<ValidatedCourseAssetAttachment>> ValidateAsync(
        Guid courseId,
        Guid assetId,
        bool isPreview,
        ResourceType? expectedResourceType = null,
        CancellationToken cancellationToken = default);
}

public sealed class CourseAssetAttachValidator : ICourseAssetAttachValidator
{
    private readonly IRepository<CourseAsset> _assetRepository;
    private readonly IDocumentLookupService _documentLookupService;
    private readonly ITenantProvider _tenantProvider;

    public CourseAssetAttachValidator(
        IRepository<CourseAsset> assetRepository,
        IDocumentLookupService documentLookupService,
        ITenantProvider tenantProvider)
    {
        _assetRepository = assetRepository;
        _documentLookupService = documentLookupService;
        _tenantProvider = tenantProvider;
    }

    public async Task<ErrorOr<ValidatedCourseAssetAttachment>> ValidateAsync(
        Guid courseId,
        Guid assetId,
        bool isPreview,
        ResourceType? expectedResourceType = null,
        CancellationToken cancellationToken = default)
    {
        var maybeTenantId = _tenantProvider.GetTenant();
        if (maybeTenantId is not { } tenantId || tenantId == Guid.Empty)
            return Error.Validation("Tenant.Required", "Tenant context is required.");

        var asset = await _assetRepository.GetById(assetId, cancellationToken);
        if (asset is null || asset.TenantId != tenantId)
            return Error.NotFound("CourseAsset.NotFound", "Course asset not found.");

        if (asset.CourseId != courseId)
            return Error.Forbidden("CourseAsset.WrongCourse", "Asset does not belong to this course.");

        if (asset.State != CourseAssetState.Available)
            return Error.Conflict("CourseAsset.NotReady", $"Cannot assign asset in state '{asset.State}'. Must be Available.");

        if (!string.Equals(asset.ResourceArn.TenantIdString, tenantId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            return Error.Forbidden("CourseAsset.InvalidArnTenant", "Asset resource ARN does not belong to this tenant.");

        var expectedService = asset.CourseAssetType switch
        {
            CourseAssetType.Video => "video",
            CourseAssetType.Document => "document",
            CourseAssetType.Assessment => "assessment",
            _ => null
        };

        if (expectedService is null || !string.Equals(asset.ResourceArn.Service, expectedService, StringComparison.OrdinalIgnoreCase))
            return Error.Validation(
                "CourseAsset.InvalidArnService",
                $"Asset ARN service '{asset.ResourceArn.Service}' does not match asset type '{asset.CourseAssetType}'.");

        if (expectedResourceType.HasValue && !MatchesResourceType(asset.CourseAssetType, expectedResourceType.Value))
            return Error.Validation(
                "CourseAsset.TypeMismatch",
                $"Asset type '{asset.CourseAssetType}' does not match resource type '{expectedResourceType.Value}'.");

        if (isPreview && (expectedResourceType == ResourceType.Assessment || asset.CourseAssetType == CourseAssetType.Assessment))
            return Error.Validation(
                "CurriculumResource.AssessmentCannotBePreview",
                "Assessment resources cannot be marked as public preview.");

        bool? documentIsPublic = null;
        if (asset.CourseAssetType == CourseAssetType.Document)
        {
            var docResult = await _documentLookupService.GetDocumentMetadataAsync(
                asset.ExternalResourceId,
                tenantId,
                cancellationToken);
            if (docResult.IsError)
                return docResult.Errors;

            if (!docResult.Value.Exists)
                return Error.NotFound("Document.NotFound", $"Document '{asset.ExternalResourceId}' was not found.");

            documentIsPublic = docResult.Value.IsPublic;
            if (!isPreview && docResult.Value.IsPublic)
                return Error.Validation(
                    "CourseAsset.PublicDocumentMustBePreview",
                    "A document stored in a public bucket cannot be attached as non-preview course content.");
        }

        return new ValidatedCourseAssetAttachment(asset, documentIsPublic);
    }

    private static bool MatchesResourceType(CourseAssetType assetType, ResourceType resourceType) =>
        (assetType, resourceType) switch
        {
            (CourseAssetType.Video, ResourceType.Video) => true,
            (CourseAssetType.Document, ResourceType.Document) => true,
            (CourseAssetType.Assessment, ResourceType.Assessment) => true,
            (_, ResourceType.Article) => true,
            _ => false
        };
}
