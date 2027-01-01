namespace AlphaZero.Modules.Documents.Application.Services;

public sealed record DocumentAccessInfo(Guid Id, Guid TenantId, bool IsPublic);

public interface IDocumentQueryService
{
    Task<DocumentAccessInfo?> GetAccessInfoAsync(Guid documentId, CancellationToken cancellationToken = default);
}
