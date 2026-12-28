using AlphaZero.Modules.Tenants.IntegrationEvents;
using MassTransit;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Notifications;

public sealed class TenantBrandingLookup(
    IRequestClient<GetTenantBrandingRequest> requestClient,
    IMemoryCache cache,
    ILogger<TenantBrandingLookup> logger) : ITenantBrandingLookup
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(15);

    public async Task<TenantBranding> GetBrandingAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty)
            return TenantBranding.PlatformDefault;

        var cacheKey = $"notifications:tenant-branding:{tenantId}";
        if (cache.TryGetValue<TenantBranding>(cacheKey, out var cached) && cached is not null)
            return cached;

        try
        {
            var response = await requestClient.GetResponse<TenantBrandingResponse>(
                new GetTenantBrandingRequest(tenantId),
                cancellationToken);

            var data = response.Message;
            if (!data.Found || string.IsNullOrWhiteSpace(data.Name))
            {
                logger.LogWarning(
                    "Tenant branding not found for tenant {TenantId}; falling back to platform branding.",
                    tenantId);
                return TenantBranding.PlatformDefault;
            }

            var primaryColor = string.IsNullOrWhiteSpace(data.PrimaryColor)
                ? TenantBranding.PlatformDefault.PrimaryColor
                : data.PrimaryColor;

            var branding = new TenantBranding(data.Name, data.LogoUrl, primaryColor);
            cache.Set(cacheKey, branding, CacheTtl);
            return branding;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Tenant branding lookup failed for tenant {TenantId}; falling back to platform branding.",
                tenantId);
            return TenantBranding.PlatformDefault;
        }
    }
}
