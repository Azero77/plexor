using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;

public record CreateAssessmentCourseAssetCommand(
    Guid AssessmentId,
    Guid TenantId,
    Guid CourseId,
    string Title
) : ICommand<Success>;

public class CreateAssessmentCourseAssetCommandValidator : AbstractValidator<CreateAssessmentCourseAssetCommand>
{
    public CreateAssessmentCourseAssetCommandValidator()
    {
        RuleFor(x => x.AssessmentId).NotEmpty();
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(256);
    }
}

public sealed class CreateAssessmentCourseAssetCommandHandler
    : IRequestHandler<CreateAssessmentCourseAssetCommand, ErrorOr<Success>>
{
    private readonly IRepository<CourseAsset> _assetRepository;

    public CreateAssessmentCourseAssetCommandHandler(IRepository<CourseAsset> assetRepository)
        => _assetRepository = assetRepository;

    public async Task<ErrorOr<Success>> Handle(
        CreateAssessmentCourseAssetCommand request, CancellationToken ct)
    {
        var assessmentArn = ResourceArn.ForAssessment(request.TenantId, request.AssessmentId);

        var existing = await _assetRepository.GetFirst(
            a => a.TenantId == request.TenantId && a.CourseId == request.CourseId && a.ResourceArn.Equals(assessmentArn),
            ct);
        if (existing is not null)
            return Result.Success;

        var assetResult = AssessmentCourseAsset.Create(
            Guid.NewGuid(),
            request.TenantId,
            assessmentArn,
            request.Title,
            request.CourseId);

        if (assetResult.IsError) return assetResult.Errors;

        _assetRepository.Add(assetResult.Value);
        return Result.Success;
    }
}
