using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;

namespace AlphaZero.Modules.Courses.Infrastructure.Consumers;

/// <summary>One tenant-resolution rule for every Courses integration consumer: message,
/// then resource ARN, then ambient provider.</summary>
internal static class TenantResolution
{
    public static Guid Resolve(Guid messageTenantId, string resourceArn, ITenantProvider provider)
    {
        if (messageTenantId != Guid.Empty)
            return messageTenantId;

        var arn = ResourceArn.Create(resourceArn ?? string.Empty);
        if (!arn.IsError && Guid.TryParse(arn.Value.TenantIdString, out var parsed) && parsed != Guid.Empty)
            return parsed;

        return provider.GetTenant() ?? Guid.Empty;
    }
}
