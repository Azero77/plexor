namespace AlphaZero.Modules.Identity.IntegrationEvents;

/// <summary>
/// Cross-module read-only query to resolve a TenantUser ID (e.g., StudentId or SubmitterId)
/// to its Keycloak GlobalUserId (IdentityId) without mirroring Email onto TenantUser (D4.1).
/// </summary>
public record GetTenantUserIdentityRequest(Guid TenantUserId, Guid TenantId);

/// <summary>
/// Identity resolution response returned to calling modules (e.g., thin Notifications).
/// When <see cref="IsLocalPrincipal"/> is true, the caller should not attempt a Keycloak lookup.
/// </summary>
public record TenantUserIdentityResponse(
    Guid TenantUserId,
    bool Exists,
    string? GlobalUserId,
    bool IsLocalPrincipal);
