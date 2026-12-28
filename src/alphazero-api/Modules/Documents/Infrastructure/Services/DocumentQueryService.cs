using AlphaZero.Modules.Documents.Application.Services;
using AlphaZero.Modules.Documents.Infrastructure.Persistance;
using AlphaZero.Shared.Infrastructure.Database;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Documents.Infrastructure.Services;

public sealed class DocumentQueryService(AppDbContext context) : IDocumentQueryService
{
    public async Task<DocumentAccessInfo?> GetAccessInfoAsync(Guid documentId, CancellationToken cancellationToken = default)
    {
        return await context.Documents
            .IgnoreQueryFilters([DbContstants.TenantFilter])
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new DocumentAccessInfo(d.Id, d.TenantId, d.IsPublic))
            .FirstOrDefaultAsync(cancellationToken);
    }
}
