using AlphaZero.Modules.Tenants.Application.Queries;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Queries.GetBySubdomain;

public record GetTenantBySubdomainQuery(string Subdomain) : IRequest<ErrorOr<TenantDto>>;

public sealed class GetTenantBySubdomainQueryHandler(ITenantQueryService tenantQueryService) : IRequestHandler<GetTenantBySubdomainQuery, ErrorOr<TenantDto>>
{
    public async Task<ErrorOr<TenantDto>> Handle(GetTenantBySubdomainQuery request, CancellationToken cancellationToken)
    {
        var tenant = await tenantQueryService.GetBySubdomainAsync(request.Subdomain, cancellationToken);
        
        if (tenant is null) 
            return Error.NotFound("Tenant.NotFound", $"No academy found for subdomain '{request.Subdomain}'.");

        return tenant;
    }
}
