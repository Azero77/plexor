using AlphaZero.Modules.Identity.Application.Policies.Queries.ListManagedPolicies;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Identity.Infrastructure.Queries;

public sealed class ManagedPolicyQueryService : IManagedPolicyQueryService
{
    private readonly AppDbContext _context;

    public ManagedPolicyQueryService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<ManagedPolicyDto>> ListAsync(
        bool includePlatform,
        CancellationToken cancellationToken = default)
    {
        var query = _context.ManagedPolicies.AsNoTracking();

        if (!includePlatform)
        {
            query = query.Where(p => p.Classification == ManagedPolicyClassification.TenantAssignable);
        }

        return await query
            .OrderBy(p => p.Name)
            .Select(p => new ManagedPolicyDto(p.Id, p.Name, p.Classification, p.Statements))
            .ToListAsync(cancellationToken);
    }
}
