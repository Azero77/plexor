using ErrorOr;

namespace AlphaZero.Shared.Authorization;

public static class TenantLifecycleErrors
{
    public static Error Suspended =>
        Error.Forbidden("Tenant.Suspended", "This academy is currently suspended.");

    public static Error NotFound =>
        Error.NotFound("Tenant.NotFound", "Tenant not found.");
}

/// <summary>
/// Cross-module guard enforcing that an Academy (Tenant) exists and is <c>Active</c>
/// before issuing tokens or serving Academy-plane requests (ADR-0017 D1.7).
/// </summary>
public interface ITenantLifecycleGuard
{
    Task<ErrorOr<Success>> EnsureActiveAsync(Guid tenantId, CancellationToken cancellationToken = default);
}
