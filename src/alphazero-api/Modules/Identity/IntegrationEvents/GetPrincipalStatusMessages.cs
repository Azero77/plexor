namespace AlphaZero.Modules.Identity.IntegrationEvents;

/// <summary>
/// Cross-module query to verify whether an Identity principal exists and is active (not soft-deleted).
/// Handled via MassTransit request-response over the in-memory module bus.
/// </summary>
public record GetPrincipalStatusRequest(Guid PrincipalId, Guid TenantId);

/// <summary>
/// Principal status response returned to calling modules (e.g., Courses plan validation).
/// </summary>
public record PrincipalStatusResponse(Guid PrincipalId, bool Exists, bool IsDeleted, Guid TenantId);
