using AlphaZero.Modules.Tenants.Application.Queries;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Queries.GetTenant;

public record GetTenantQuery(Guid Id) : IRequest<ErrorOr<TenantDto>>;

public sealed class GetTenantQueryHandler(ITenantQueryService tenantQueryService) : IRequestHandler<GetTenantQuery, ErrorOr<TenantDto>>
{
    public async Task<ErrorOr<TenantDto>> Handle(GetTenantQuery request, CancellationToken cancellationToken)
    {
        var tenant = await tenantQueryService.GetByIdAsync(request.Id, cancellationToken);
        if (tenant is null) return Error.NotFound("Tenant.NotFound", "Tenant not found.");

        return tenant;
    }
}
