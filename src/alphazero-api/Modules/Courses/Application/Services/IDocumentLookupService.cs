using ErrorOr;

namespace AlphaZero.Modules.Courses.Application.Services;

public sealed record DocumentMetadataResult(
    Guid DocumentId,
    bool Exists,
    bool IsPublic,
    string? Title = null,
    string? FileType = null,
    long FileSizeBytes = 0);

/// <summary>
/// Cross-module read-only lookup to Documents for validating document visibility rules
/// when attaching a document course asset to a curriculum placement.
/// </summary>
public interface IDocumentLookupService
{
    Task<ErrorOr<DocumentMetadataResult>> GetDocumentMetadataAsync(
        Guid documentId,
        Guid tenantId,
        CancellationToken cancellationToken = default);
}
