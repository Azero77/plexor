using AlphaZero.Modules.Tenants.Application.Tenants.Queries.GetBySubdomain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Tenants.Presentation.Endpoints.LookupTenant;

public sealed record LookupTenantRequest { public string? Subdomain { get; init; } }

public sealed record LookupTenantBranding(
    string PrimaryColor,
    string? SecondaryColor,
    string? LogoUrl,
    string? DarkModeLogoUrl,
    string? FaviconUrl);

public sealed record LookupTenantResponse(
    Guid Id,
    string Subdomain,
    string Name,
    string Status,
    LookupTenantBranding Branding);

public sealed class LookupTenantSummary : Summary<LookupTenantEndpoint>
{
    public LookupTenantSummary()
    {
        Summary = "Looks up tenant by subdomain";
        Description = "Publicly resolves academy branding and metadata based on the subdomain. Response is cached at the edge.";
        Response<LookupTenantResponse>(200, "Tenant details and dynamic branding retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Invalid or missing subdomain");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Tenant not found (Tenant.NotFound)");
    }
}

public sealed class LookupTenantEndpoint(TenantsModule module) : Endpoint<LookupTenantRequest, LookupTenantResponse>
{
    public override void Configure()
    {
        Get("/tenants/lookup");
        AllowAnonymous();
        Description(d => d.WithTags("Tenants"));
        Summary(new LookupTenantSummary());
    }

    public override async Task HandleAsync(LookupTenantRequest req, CancellationToken ct)
    {
        var query = new GetTenantBySubdomainQuery(req.Subdomain);
        var result = await module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var tenant = result.Value;
        var response = new LookupTenantResponse(
            tenant.Id,
            tenant.Subdomain,
            tenant.Name,
            tenant.Status,
            new LookupTenantBranding(
                tenant.PrimaryColor,
                tenant.SecondaryColor,
                tenant.LogoUrl,
                tenant.DarkModeLogoUrl,
                tenant.FaviconUrl)
        );

        HttpContext.Response.Headers.CacheControl = "public, max-age=300, s-maxage=86400, stale-while-revalidate=86400";

        await Send.OkAsync(response, ct);
    }
}
