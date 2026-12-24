using AlphaZero.Shared.Application;
using ErrorOr;

namespace AlphaZero.Modules.Tenants.Infrastructure.Persistance;

public sealed class TenantsDbConstraintErrorMapper : IDbConstraintErrorMapper
{
    private static readonly IReadOnlyDictionary<string, Error> ConstraintErrors =
        new Dictionary<string, Error>(StringComparer.Ordinal)
        {
            ["IX_Tenants_Subdomain"] = Error.Conflict(
                "Tenant.SubdomainNotUnique",
                "The subdomain is already in use.")
        };

    public Error? Map(DbConstraintError constraintError)
    {
        if (!string.IsNullOrEmpty(constraintError.ConstraintName)
            && ConstraintErrors.TryGetValue(constraintError.ConstraintName, out var byConstraint))
        {
            return byConstraint;
        }

        return null;
    }
}
