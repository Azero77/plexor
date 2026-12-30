using AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;
using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Items;

public record CurriculumResourceDto(
    Guid Id,
    int Order,
    string ResourceType,
    Guid? CourseAssetId,          // Layer 2 — the pool asset id (single source of truth)
    bool IsPreview = false,
    double? DurationSeconds = null,
    string? DocumentTitle = null,
    string? DocumentType = null,
    bool? IsPublic = null,
    string? VariantName = null,
    string? TextContent = null)
{
    public static CurriculumResourceDto From(CurriculumResource resource) => resource switch
    {
        VideoCurriculumResource v => new(
            v.Id, v.Order, v.ResourceType.ToString(), v.CourseAssetId,
            IsPreview: v.IsPreview,
            DurationSeconds: v.DurationSeconds),

        DocumentCurriculumResource d => new(
            d.Id, d.Order, d.ResourceType.ToString(), d.CourseAssetId,
            IsPreview: d.IsPreview,
            DocumentTitle: d.Title, DocumentType: d.DocumentType,
            IsPublic: d.IsPublic, VariantName: d.VariantName),

        ArticleCurriculumResource a => new(
            a.Id, a.Order, a.ResourceType.ToString(), a.CourseAssetId,
            IsPreview: a.IsPreview,
            TextContent: a.TextContent),

        AssessmentCurriculumResource q => new(
            q.Id, q.Order, q.ResourceType.ToString(), q.CourseAssetId,
            IsPreview: q.IsPreview),

        _ => new(resource.Id, resource.Order, resource.ResourceType.ToString(), resource.CourseAssetId, IsPreview: resource.IsPreview)
    };
}

public record CurriculumItemDto(
    Guid Id,
    Guid SectionId,
    string Title,
    string MainType,
    int Order,
    int BitIndex,
    JsonElement Content,
    List<CurriculumResourceDto>? Resources = null)
{
    private static readonly JsonElement EmptyArrayElement = JsonDocument.Parse("[]").RootElement.Clone();

    public static CurriculumItemDto From(CurriculumItem item, JsonElement? rawContent = null)
    {
        var content = rawContent.HasValue && rawContent.Value.ValueKind != JsonValueKind.Undefined
            ? rawContent.Value.Clone()
            : EmptyArrayElement;

        var resources = item.Resources.Select(CurriculumResourceDto.From).ToList();

        return new CurriculumItemDto(
            item.Id,
            item.SectionId,
            item.Title,
            item.MainResourceType.ToString(),
            item.Order,
            item.BitIndex,
            content,
            resources);
    }
}

public static class CurriculumResourceParser
{
    public static (List<CurriculumResource> Resources, List<string> Warnings) Parse(string mainType, JsonElement content)
    {
        var resources = new List<CurriculumResource>();
        var warnings = new List<string>();
        if (content.ValueKind != JsonValueKind.Array)
            return (resources, warnings);

        int order = 0;
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;

            var type = block.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : mainType;
            Guid? courseAssetId = null;
            if (block.TryGetProperty("courseAssetId", out var caProp) && Guid.TryParse(caProp.GetString(), out var caId))
            {
                courseAssetId = caId;
            }

            var normalizedType = (type ?? mainType).ToLowerInvariant();

            if (!courseAssetId.HasValue)
            {
                // A curriculum resource can only exist as a placement of a CourseAsset pool entry.
                // External ids (videoId / documentId / assessmentId) are Layer-1 identities and must
                // NEVER be ingested here — doing so would violate the CourseAssets foreign key.
                warnings.Add($"Skipped {normalizedType} block at index {order}: missing courseAssetId");
                continue;
            }

            var isPreview = block.TryGetProperty("isPreview", out var previewProp) && previewProp.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? previewProp.GetBoolean()
                : false;

            if (normalizedType is "video")
            {
                var duration = block.TryGetProperty("durationSeconds", out var dProp) && dProp.TryGetDouble(out var d) ? d : 0;
                resources.Add(new VideoCurriculumResource(Guid.NewGuid(), order++, courseAssetId.Value, duration, isPreview));
            }
            else if (normalizedType is "document")
            {
                var title = block.TryGetProperty("title", out var tProp) ? tProp.GetString() ?? "Document" : "Document";
                var docType = block.TryGetProperty("documentType", out var dtProp) ? dtProp.GetString() ?? "pdf" : "pdf";
                var isPublic = block.TryGetProperty("isPublic", out var pubProp) && pubProp.ValueKind is JsonValueKind.True or JsonValueKind.False && pubProp.GetBoolean();
                var variant = block.TryGetProperty("variantName", out var varProp) ? varProp.GetString() : null;

                // Client-supplied docUri is ignored; DocUri stays internal-only (ADR-0020).
                resources.Add(new DocumentCurriculumResource(Guid.NewGuid(), order++, title, courseAssetId.Value, docType, isPublic, variant, isPreview));
            }
            else if (normalizedType is "quiz" or "assessment")
            {
                if (isPreview)
                {
                    warnings.Add($"Assessment block at index {order} cannot be marked as public preview.");
                }
                resources.Add(new AssessmentCurriculumResource(Guid.NewGuid(), order++, courseAssetId.Value));
            }
            else
            {
                // Article / text / inline
                resources.Add(new ArticleCurriculumResource(Guid.NewGuid(), order++, block, courseAssetId, isPreview));
            }
        }

        return (resources, warnings);
    }
}

public record CreateCourseSectionItemCommand(
    Guid CourseId,
    Guid SectionId,
    string Title,
    string MainType,
    JsonElement Content) : ICommand<CurriculumItemDto>;

public record UpdateCourseSectionItemCommand(
    Guid CourseId,
    Guid SectionId,
    Guid ItemId,
    string Title,
    string MainType,
    JsonElement Content) : ICommand<CurriculumItemDto>;

public record DeleteCourseSectionItemCommand(
    Guid CourseId,
    Guid SectionId,
    Guid ItemId) : ICommand<Success>;

public class CreateCourseSectionItemCommandValidator : AbstractValidator<CreateCourseSectionItemCommand>
{
    public CreateCourseSectionItemCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(256);
        RuleFor(x => x.MainType).NotEmpty().Must(CurriculumItem.IsValidMainType)
            .WithMessage($"MainType must be one of: {string.Join(", ", CurriculumItem.ValidMainTypes)}.");
    }
}

public class UpdateCourseSectionItemCommandValidator : AbstractValidator<UpdateCourseSectionItemCommand>
{
    public UpdateCourseSectionItemCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
        RuleFor(x => x.ItemId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(256);
        RuleFor(x => x.MainType).NotEmpty().Must(CurriculumItem.IsValidMainType)
            .WithMessage($"MainType must be one of: {string.Join(", ", CurriculumItem.ValidMainTypes)}.");
    }
}

public class DeleteCourseSectionItemCommandValidator : AbstractValidator<DeleteCourseSectionItemCommand>
{
    public DeleteCourseSectionItemCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
        RuleFor(x => x.ItemId).NotEmpty();
    }
}

public sealed class CourseSectionItemHandlers :
    IRequestHandler<CreateCourseSectionItemCommand, ErrorOr<CurriculumItemDto>>,
    IRequestHandler<UpdateCourseSectionItemCommand, ErrorOr<CurriculumItemDto>>,
    IRequestHandler<DeleteCourseSectionItemCommand, ErrorOr<Success>>
{
    private readonly ICourseRepository _courseRepository;
    private readonly ICourseAssetAttachValidator _attachValidator;
    private readonly ILogger<CourseSectionItemHandlers> _logger;

    public CourseSectionItemHandlers(
        ICourseRepository courseRepository,
        ICourseAssetAttachValidator attachValidator,
        ILogger<CourseSectionItemHandlers> logger)
    {
        _courseRepository = courseRepository;
        _attachValidator = attachValidator;
        _logger = logger;
    }

    public async Task<ErrorOr<CurriculumItemDto>> Handle(
        CreateCourseSectionItemCommand request, CancellationToken cancellationToken)
    {
        var course = await _courseRepository.Query(request.CourseId)
            .WithSection(request.SectionId)
            .WithItems()
            .ExecuteAsync(cancellationToken);
        if (course is null)
            return Error.NotFound("Course.NotFound", "Course not found.");

        var (resources, parseWarnings) = CurriculumResourceParser.Parse(request.MainType, request.Content);
        LogParseWarnings(parseWarnings, "create");

        var previewError = RejectAssessmentPreview(request.MainType, request.Content);
        if (previewError is not null)
            return previewError.Value;

        var validationResult = await ValidateResourcesAsync(request.CourseId, resources, cancellationToken);
        if (validationResult.IsError)
            return validationResult.Errors;

        // Creation is a single domain operation: it allocates the stable BitIndex, attaches the
        // item to the section, and raises CurriculumItemAddedDomainEvent so the active-mask
        // update commits atomically with the curriculum change.
        var itemResult = course.AddItem(request.SectionId, request.Title, CurriculumItem.ParseMainType(request.MainType), resources);

        if (itemResult.IsError)
            return itemResult.Errors;

        _courseRepository.Update(course);
        _logger.LogInformation("Added curriculum item {ItemId} to course {CourseId}, section {SectionId}.",
            itemResult.Value.Id, request.CourseId, request.SectionId);

        return CurriculumItemDto.From(itemResult.Value, request.Content);
    }

    public async Task<ErrorOr<CurriculumItemDto>> Handle(
        UpdateCourseSectionItemCommand request, CancellationToken cancellationToken)
    {
        var course = await _courseRepository.Query(request.CourseId)
            .WithSection(request.SectionId)
            .WithItems()
            .WithResources()
            .ExecuteAsync(cancellationToken);
        if (course is null)
            return Error.NotFound("Course.NotFound", "Course not found.");

        var section = course.Sections.FirstOrDefault(s => s.Id == request.SectionId && !s.IsDeleted);
        if (section is null)
            return Error.NotFound("Course.Section", "Section not found.");

        var item = section.Items.FirstOrDefault(i => i.Id == request.ItemId && !i.IsDeleted);
        if (item is null)
            return Error.NotFound("CurriculumItem.NotFound", "Item not found in section.");

        var (newResources, parseWarnings) = CurriculumResourceParser.Parse(request.MainType, request.Content);
        LogParseWarnings(parseWarnings, "update");

        var previewError = RejectAssessmentPreview(request.MainType, request.Content);
        if (previewError is not null)
            return previewError.Value;

        var validationResult = await ValidateResourcesAsync(request.CourseId, newResources, cancellationToken);
        if (validationResult.IsError)
            return validationResult.Errors;

        var mainType = CurriculumItem.ParseMainType(request.MainType);

        var updateResult = section.UpdateItem(request.ItemId, request.Title, mainType, newResources);
        if (updateResult.IsError)
            return updateResult.Errors;

        _courseRepository.Update(course);
        _logger.LogInformation("Updated curriculum item {ItemId} in course {CourseId}.",
            request.ItemId, request.CourseId);

        return CurriculumItemDto.From(item, request.Content);
    }

    public async Task<ErrorOr<Success>> Handle(
        DeleteCourseSectionItemCommand request, CancellationToken cancellationToken)
    {
        var course = await _courseRepository.Query(request.CourseId)
            .WithSection(request.SectionId)
            .WithItems()
            .ExecuteAsync(cancellationToken);
        if (course is null)
            return Error.NotFound("Course.NotFound", "Course not found.");

        // Removal is a single domain operation: it captures the BitIndex BEFORE the item is
        // soft-deleted and raises CurriculumItemDeletedDomainEvent so the position is
        // deactivated on the course mask in the same transaction (no index shifts, no
        // enrollment updates).
        var removeResult = course.RemoveItem(request.SectionId, request.ItemId);
        if (removeResult.IsError)
            return removeResult.Errors;

        _courseRepository.Update(course);
        _logger.LogInformation("Deleted curriculum item {ItemId} from course {CourseId}.",
            request.ItemId, request.CourseId);

        return Result.Success;
    }

    private static Error? RejectAssessmentPreview(string mainType, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var type = block.TryGetProperty("type", out var typeProp) ? typeProp.GetString() : mainType;
            var normalized = (type ?? mainType).ToLowerInvariant();
            if (normalized is "quiz" or "assessment"
                && block.TryGetProperty("isPreview", out var previewProp)
                && previewProp.ValueKind == JsonValueKind.True)
            {
                return Error.Validation(
                    "CurriculumResource.AssessmentCannotBePreview",
                    "Assessment resources cannot be marked as public preview.");
            }
        }

        return null;
    }

    private async Task<ErrorOr<Success>> ValidateResourcesAsync(
        Guid courseId,
        List<CurriculumResource> resources,
        CancellationToken cancellationToken)
    {
        foreach (var resource in resources)
        {
            if (resource.CourseAssetId is not { } assetId)
                continue;

            var validation = await _attachValidator.ValidateAsync(
                courseId,
                assetId,
                resource.IsPreview,
                resource.ResourceType,
                cancellationToken);
            if (validation.IsError)
                return validation.Errors;
        }

        return Result.Success;
    }

    private void LogParseWarnings(List<string> warnings, string operation)
    {
        foreach (var warning in warnings)
        {
            _logger.LogWarning("Curriculum resource parse warning ({Operation}): {Warning}",
                operation, warning);
        }
    }
}
