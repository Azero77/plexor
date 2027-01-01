using ErrorOr;

namespace AlphaZero.Modules.Courses.Application.Services;

public sealed record VideoMetadataResult(
    Guid VideoId,
    bool Exists,
    string? Title = null,
    string? Status = null,
    string? Duration = null,
    string? RelativeUrl = null);

public interface IVideoLookupService
{
    Task<ErrorOr<VideoMetadataResult>> GetVideoMetadataAsync(
        Guid videoId,
        Guid tenantId,
        CancellationToken cancellationToken = default);
}
