using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Documents.IntegrationEvents;
using ErrorOr;
using MassTransit;

namespace AlphaZero.Modules.Courses.Infrastructure.RequestResponseMessaging;

public sealed class DocumentLookupService : IDocumentLookupService
{
    private readonly IRequestClient<DocumentExistsQuery> _requestClient;

    public DocumentLookupService(IBus moduleBus)
    {
        _requestClient = moduleBus.CreateRequestClient<DocumentExistsQuery>();
    }

    public async Task<ErrorOr<DocumentMetadataResult>> GetDocumentMetadataAsync(
        Guid documentId,
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var response = await _requestClient.GetResponse<DocumentExistsResponse, DocumentNotFoundResponse>(
            new DocumentExistsQuery(documentId, tenantId),
            cancellationToken);

        if (response.Is(out Response<DocumentExistsResponse>? existsResponse))
        {
            return new DocumentMetadataResult(
                documentId,
                existsResponse.Message.Exists,
                existsResponse.Message.IsPublic,
                existsResponse.Message.Title,
                existsResponse.Message.FileType,
                existsResponse.Message.FileSizeBytes);
        }

        return new DocumentMetadataResult(documentId, Exists: false, IsPublic: false);
    }
}
