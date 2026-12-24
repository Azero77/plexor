using System.Linq.Expressions;
using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Modules.Tenants.Infrastructure.Persistance;
using AlphaZero.Shared.Queries;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Tenants.Infrastructure.Queries;

public class TenantQueryService : ITenantQueryService
{
    private static readonly Expression<Func<Tenant, TenantDto>> ToDto = t => new TenantDto(
        t.Id,
        t.Name,
        t.Subdomain,
        t.Branding.LogoUrl,
        t.Branding.PrimaryColor,
        t.Branding.SecondaryColor,
        t.Branding.DarkModeLogoUrl,
        t.Branding.FaviconUrl,
        t.Status.ToString(),
        t.CreatedAt);

    private readonly AppDbContext _context;

    public TenantQueryService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<TenantDto?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.Set<Tenant>()
            .AsNoTracking()
            .Where(t => t.Id == id)
            .Select(ToDto)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<TenantDto?> GetBySubdomainAsync(string subdomain, CancellationToken cancellationToken = default)
    {
        var normalized = subdomain.ToLowerInvariant();

        return await _context.Set<Tenant>()
            .AsNoTracking()
            .Where(t => t.Subdomain == normalized)
            .Select(ToDto)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<PagedResult<TenantDto>> ListTenantsAsync(string? search, int page, int perPage, CancellationToken cancellationToken = default)
    {
        var query = _context.Set<Tenant>().AsNoTracking();

        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(t => t.Name.Contains(search) || t.Subdomain.Contains(search));
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var items = await query
            .OrderBy(t => t.Name)
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .Select(ToDto)
            .ToListAsync(cancellationToken);

        return new PagedResult<TenantDto>(items, totalCount, page, perPage);
    }
}
