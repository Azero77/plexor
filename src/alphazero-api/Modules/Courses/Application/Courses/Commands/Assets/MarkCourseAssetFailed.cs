using AlphaZero.Modules.Courses.Domain.Aggregates.Courses;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;

public record MarkCourseAssetFailedCommand(
    Guid TenantId,
    ResourceArn ResourceArn,
    string Reason) : ICommand<Success>;

public class MarkCourseAssetFailedCommandValidator : AbstractValidator<MarkCourseAssetFailedCommand>
{
    public MarkCourseAssetFailedCommandValidator()
    {
        RuleFor(x => x.TenantId).NotEmpty();
        RuleFor(x => x.ResourceArn).NotNull();
        RuleFor(x => x.Reason).NotEmpty();
    }
}

public sealed class MarkCourseAssetFailedCommandHandler 
    : IRequestHandler<MarkCourseAssetFailedCommand, ErrorOr<Success>>
{
    private readonly IRepository<CourseAsset> _assetRepository;
    private readonly ILogger<MarkCourseAssetFailedCommandHandler> _logger;

    public MarkCourseAssetFailedCommandHandler(
        IRepository<CourseAsset> assetRepository,
        ILogger<MarkCourseAssetFailedCommandHandler> logger)
    {
        _assetRepository = assetRepository;
        _logger = logger;
    }

    public async Task<ErrorOr<Success>> Handle(
        MarkCourseAssetFailedCommand request, CancellationToken ct)
    {
        var assets = await _assetRepository.Get(
            a => a.TenantId == request.TenantId && a.ResourceArn.Equals(request.ResourceArn),
            ct);
        if (assets.Count == 0)
        {
            _logger.LogDebug("No course asset found for resource {ResourceArn}, skipping", request.ResourceArn);
            return Result.Success;
        }

        foreach (var asset in assets)
        {
            if (asset.State != CourseAssetState.Pending)
                continue;

            var result = asset.MarkFailed();
            if (result.IsError) return result.Errors;

            _assetRepository.Update(asset);
            _logger.LogWarning("CourseAsset {AssetId} ({ResourceArn}) marked as failed. Reason: {Reason}",
                asset.Id, request.ResourceArn, request.Reason);
        }

        return Result.Success;
    }
}
