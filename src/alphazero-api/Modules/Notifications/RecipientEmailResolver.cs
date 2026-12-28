using AlphaZero.Modules.Identity.IntegrationEvents;
using MassTransit;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Notifications;

public sealed class RecipientEmailResolver(
    IRequestClient<GetTenantUserIdentityRequest> identityClient,
    IKeycloakUserEmailLookup keycloakEmailLookup,
    ILogger<RecipientEmailResolver> logger) : IRecipientEmailResolver
{
    public Task<string?> ResolveStudentEmailAsync(Guid tenantId, Guid studentId, CancellationToken cancellationToken = default) =>
        ResolveByUserIdAsync(tenantId, studentId, "student", cancellationToken);

    public Task<string?> ResolveSubmitterEmailAsync(Guid tenantId, Guid? submitterId, CancellationToken cancellationToken = default)
    {
        if (!submitterId.HasValue || submitterId.Value == Guid.Empty)
        {
            logger.LogWarning(
                "No submitter ID provided for tenant {TenantId}; skipping notification.",
                tenantId);
            return Task.FromResult<string?>(null);
        }

        return ResolveByUserIdAsync(tenantId, submitterId.Value, "submitter", cancellationToken);
    }

    private async Task<string?> ResolveByUserIdAsync(
        Guid tenantId,
        Guid userId,
        string recipientRole,
        CancellationToken cancellationToken)
    {
        var response = await identityClient.GetResponse<TenantUserIdentityResponse>(
            new GetTenantUserIdentityRequest(userId, tenantId),
            cancellationToken);

        var identity = response.Message;
        if (!identity.Exists)
        {
            logger.LogWarning(
                "Could not locate {RecipientRole} {UserId} in tenant {TenantId}; skipping notification.",
                recipientRole,
                userId,
                tenantId);
            return null;
        }

        if (identity.IsLocalPrincipal || string.IsNullOrWhiteSpace(identity.GlobalUserId))
        {
            logger.LogWarning(
                "Local PrincipalType.User {RecipientRole} {UserId} in tenant {TenantId} has no email; skipping notification gracefully.",
                recipientRole,
                userId,
                tenantId);
            return null;
        }

        var email = await keycloakEmailLookup.GetEmailByGlobalUserIdAsync(identity.GlobalUserId, cancellationToken);
        if (string.IsNullOrWhiteSpace(email))
        {
            logger.LogWarning(
                "No email found in Keycloak for {RecipientRole} {UserId} (GlobalUserId {GlobalUserId}) in tenant {TenantId}; skipping notification.",
                recipientRole,
                userId,
                identity.GlobalUserId,
                tenantId);
            return null;
        }

        return email;
    }
}
