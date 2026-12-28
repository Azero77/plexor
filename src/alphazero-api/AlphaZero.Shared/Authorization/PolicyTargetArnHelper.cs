using AlphaZero.Shared.Domain;

namespace AlphaZero.Shared.Authorization;

public static class PolicyTargetArnHelper
{
    public static string ResolveTenantSegment(AuthorizationContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.ResourceTenantId))
            return context.ResourceTenantId;

        return context.TenantId is null || context.TenantId == Guid.Empty
            ? ResourceArn.GlobalTenant
            : context.TenantId.Value.ToString();
    }
}
