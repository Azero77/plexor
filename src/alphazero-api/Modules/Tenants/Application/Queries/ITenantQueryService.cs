using AlphaZero.Shared.Queries;

namespace AlphaZero.Modules.Tenants.Application.Queries;

public interface ITenantQueryService
{
    Task<TenantDto?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<TenantDto?> GetBySubdomainAsync(string subdomain, CancellationToken cancellationToken = default);
    Task<PagedResult<TenantDto>> ListTenantsAsync(string? search, int page, int perPage, CancellationToken cancellationToken = default);
}
