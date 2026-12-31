using MediatR;

namespace AlphaZero.Modules.Documents.IntegrationEvents;

public record DocumentExistsQuery(Guid DocumentId, Guid TenantId) : IRequest<DocumentExistsResponse>;

public record DocumentExistsResponse(
    bool Exists,
    string? Title = null,
    string? FileType = null,
    long FileSizeBytes = 0,
    bool IsPublic = false);

public record DocumentNotFoundResponse(Guid DocumentId);

public sealed record GetCourseDocumentDeliveryRequest(
    Guid TenantId,
    Guid DocumentId,
    string? VariantName,
    int UrlTtlSeconds);

public sealed record GetCourseDocumentDeliveryResponse(
    bool Found,
    bool IsPublic,
    string? FileName,
    string? ContentType,
    long? FileSizeBytes,
    string? DownloadUrl,
    DateTimeOffset? ExpiresAt,
    string? ErrorCode);

/// <summary>
/// Fact: Document metadata has changed.
/// Used by Courses module to sync its materialized view (Read Model).
/// </summary>
public record DocumentMetadataChangedIntegrationEvent(
    Guid DocumentId,
    Guid TenantId,
    string Title,
    string? Description,
    string FileType,
    long FileSizeBytes);


public record DocumentUploadInitiatedEvent(
    Guid DocumentId,
    Guid TenantId,
    string Title = "",
    string FileName = "",
    string ContentType = "",
    long FileSizeBytes = 0,
    string? TargetResourceArn = null);

public record DocumentProcessingRequestedEvent(
    Guid DocumentId,
    Guid TenantId,
    string S3Key,
    string FileHash,
    long Size);

public record DocumentUploadedToStorageEvent(
    Guid DocumentId,
    Guid TenantId,
    string S3Key,
    string FileHash,
    long Size,
    bool IsPublic = false);

public record DocumentProcessingCompletedEvent(
    Guid DocumentId,
    Guid TenantId,
    string PayloadJson,
    bool IsPublic = false);

public record DocumentProcessingFaultedEvent(
    Guid DocumentId,
    Guid TenantId,
    string ErrorMessage);

public record DocumentStatusChangedIntegrationEvent(
    Guid DocumentId,
    Guid TenantId,
    string Status);
