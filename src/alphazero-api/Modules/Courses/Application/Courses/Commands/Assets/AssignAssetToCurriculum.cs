using AlphaZero.Modules.Courses.Application.Repositories;
using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Repositores;
using ErrorOr;
using FluentValidation;
using MediatR;
using System.Text.Json;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;

public record AssignAssetToCurriculumCommand(
    Guid CourseId,
    Guid SectionId,
    Guid AssetId,
    string Title,
    JsonElement? Metadata = null,
    bool IsPreview = false
) : ICommand<Guid>;

public class AssignAssetToCurriculumCommandValidator : AbstractValidator<AssignAssetToCurriculumCommand>
{
    public AssignAssetToCurriculumCommandValidator()
    {
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.SectionId).NotEmpty();
        RuleFor(x => x.AssetId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(256);
    }
}

public sealed class AssignAssetToCurriculumCommandHandler 
    : IRequestHandler<AssignAssetToCurriculumCommand, ErrorOr<Guid>>
{
    private readonly ICourseRepository _courseRepository;
    private readonly ICourseAssetAttachValidator _attachValidator;

    public AssignAssetToCurriculumCommandHandler(
        ICourseRepository courseRepository,
        ICourseAssetAttachValidator attachValidator)
    {
        _courseRepository = courseRepository;
        _attachValidator = attachValidator;
    }

    public async Task<ErrorOr<Guid>> Handle(
        AssignAssetToCurriculumCommand request, CancellationToken ct)
    {
        var validation = await _attachValidator.ValidateAsync(
            request.CourseId,
            request.AssetId,
            request.IsPreview,
            expectedResourceType: null,
            cancellationToken: ct);
        if (validation.IsError)
            return validation.Errors;

        var asset = validation.Value.Asset;

        var course = await _courseRepository.Query(request.CourseId)
            .WithSection(request.SectionId)
            .WithItems()
            .ExecuteAsync(ct);
        if (course is null)
            return Error.NotFound("Course.NotFound", "Course not found.");

        var section = course.Sections.FirstOrDefault(s => s.Id == request.SectionId && !s.IsDeleted);
        if (section is null)
            return Error.NotFound("Course.Section", "Section not found.");

        CurriculumResource resource = asset.CourseAssetType switch
        {
            CourseAssetType.Video => new VideoCurriculumResource(Guid.NewGuid(), 0, asset.Id, isPreview: request.IsPreview),
            CourseAssetType.Document => new DocumentCurriculumResource(
                Guid.NewGuid(),
                0,
                request.Title,
                asset.Id,
                isPublic: validation.Value.DocumentIsPublic ?? false,
                isPreview: request.IsPreview),
            CourseAssetType.Assessment => new AssessmentCurriculumResource(Guid.NewGuid(), 0, asset.Id),
            _ => new ArticleCurriculumResource(Guid.NewGuid(), 0, request.Metadata ?? default, asset.Id, isPreview: request.IsPreview)
        };

        ResourceType mainType = asset.CourseAssetType switch
        {
            CourseAssetType.Video => ResourceType.Video,
            CourseAssetType.Document => ResourceType.Document,
            CourseAssetType.Assessment => ResourceType.Assessment,
            _ => ResourceType.Article
        };

        // Single domain operation: BitIndex allocation + item addition + CurriculumItemAddedDomainEvent
        // (the active-mask bit for the new position is activated in the same transaction).
        var itemResult = course.AddItem(request.SectionId, request.Title, mainType, new[] { resource });

        if (itemResult.IsError)
            return itemResult.Errors;

        _courseRepository.Update(course);
        return itemResult.Value.Id;
    }
}
