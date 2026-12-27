using AlphaZero.Modules.Identity.Application.Principals.Queries.ListPrincipals;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Shared.Queries;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Identity.Infrastructure.Queries;

public sealed class PrincipalQueryService : IPrincipalQueryService
{
    private readonly AppDbContext _context;

    public PrincipalQueryService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<PagedResult<PrincipalDto>> ListAsync(
        Guid tenantId,
        string? search,
        PrincipalType? principalType,
        bool includeDeleted,
        int page,
        int perPage,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Principals
            .AsNoTracking()
            .Where(p => p.TenantId == tenantId);

        if (!includeDeleted)
        {
            query = query.Where(p => !p.IsDeleted);
        }

        if (principalType.HasValue)
        {
            query = query.Where(p => p.PrincipalType == principalType.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.ToLowerInvariant();
            query = query.Where(p =>
                p.Username.ToLower().Contains(term) ||
                p.Name.ToLower().Contains(term));
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderBy(p => p.Username)
            .ThenBy(p => p.Id)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .Select(p => new PrincipalDto(
                p.Id,
                p.Username,
                p.Name,
                p.PrincipalType,
                p.PrincipalScopePattern,
                p.IsDeleted))
            .ToListAsync(cancellationToken);

        return new PagedResult<PrincipalDto>(items, totalCount, page, perPage);
    }
}
