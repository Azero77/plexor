using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;

public record CreateDocumentCourseAssetCommand(
    Guid DocumentId,
    Guid TenantId,
    Guid CourseId,
    string Title,
    string FileName,
    string ContentType,
    long FileSizeBytes
) : ICommand<Success>;

public class CreateDocumentCourseAssetCommandValidator : AbstractValidator<CreateDocumentCourseAssetCommand>
{
    public CreateDocumentCourseAssetCommandValidator()
    {
        RuleFor(x => x.DocumentId).NotEmpty();
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.CourseId).NotEmpty();
        RuleFor(x => x.Title).NotEmpty().MaximumLength(256);
        RuleFor(x => x.FileName).NotEmpty().MaximumLength(256);
    }
}

public sealed class CreateDocumentCourseAssetCommandHandler
    : IRequestHandler<CreateDocumentCourseAssetCommand, ErrorOr<Success>>
{
    private readonly IRepository<CourseAsset> _assetRepository;

    public CreateDocumentCourseAssetCommandHandler(IRepository<CourseAsset> assetRepository)
        => _assetRepository = assetRepository;

    public async Task<ErrorOr<Success>> Handle(
        CreateDocumentCourseAssetCommand request, CancellationToken ct)
    {
        var docArn = ResourceArn.ForDocument(request.TenantId, request.DocumentId);

        var existing = await _assetRepository.GetFirst(
            a => a.TenantId == request.TenantId && a.CourseId == request.CourseId && a.ResourceArn.Equals(docArn),
            ct);
        if (existing is not null)
            return Result.Success;

        var assetResult = DocumentCourseAsset.Create(
            Guid.NewGuid(),
            request.TenantId,
            docArn,
            request.Title,
            request.CourseId,
            request.FileName,
            request.FileSizeBytes,
            request.ContentType);

        if (assetResult.IsError) return assetResult.Errors;

        _assetRepository.Add(assetResult.Value);
        return Result.Success;
    }
}
