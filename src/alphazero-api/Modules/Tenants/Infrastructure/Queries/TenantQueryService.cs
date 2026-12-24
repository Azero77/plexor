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

    private const string LikeEscapeChar = @"\";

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
        var normalized = Tenant.NormalizeSubdomain(subdomain);

        return await _context.Set<Tenant>()
            .AsNoTracking()
            .Where(t => t.Subdomain == normalized)
            .Select(ToDto)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<PagedResult<TenantDto>> ListTenantsAsync(string? search, int page, int perPage, CancellationToken cancellationToken = default)
    {
        var query = _context.Set<Tenant>().AsNoTracking();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{EscapeLikePattern(search.Trim())}%";
            query = query.Where(t =>
                EF.Functions.ILike(t.Name, pattern, LikeEscapeChar) ||
                EF.Functions.ILike(t.Subdomain, pattern, LikeEscapeChar));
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

    private static string EscapeLikePattern(string keyword) => keyword
        .Replace(LikeEscapeChar, LikeEscapeChar + LikeEscapeChar)
        .Replace("%", LikeEscapeChar + "%")
        .Replace("_", LikeEscapeChar + "_");
}
