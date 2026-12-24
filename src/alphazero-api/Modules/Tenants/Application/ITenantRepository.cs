using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;

namespace AlphaZero.Modules.Tenants.Application;

public interface ITenantRepository : IRepository<Tenant>
{
    Task<bool> IsSubdomainUniqueAsync(string subdomain, CancellationToken ct = default);
    Task<Tenant?> GetBySubdomainAsync(string subdomain, CancellationToken ct = default);
}
