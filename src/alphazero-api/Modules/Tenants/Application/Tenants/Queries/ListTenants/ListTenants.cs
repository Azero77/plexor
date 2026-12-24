using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Queries.ListTenants;

public record ListTenantsQuery(string? Search = null, int Page = 1, int PerPage = 10) : IRequest<ErrorOr<PagedResult<TenantDto>>>;

public sealed class ListTenantsQueryValidator : AbstractValidator<ListTenantsQuery>
{
    public const int MaxSearchLength = 256;

    public ListTenantsQueryValidator()
    {
        RuleFor(x => x.Search).MaximumLength(MaxSearchLength);
        RuleFor(x => x.Page).ValidPage();
        RuleFor(x => x.PerPage).ValidPerPage();
    }
}

public sealed class ListTenantsQueryHandler(ITenantQueryService tenantQueryService) : IRequestHandler<ListTenantsQuery, ErrorOr<PagedResult<TenantDto>>>
{
    public async Task<ErrorOr<PagedResult<TenantDto>>> Handle(ListTenantsQuery request, CancellationToken cancellationToken)
    {
        return await tenantQueryService.ListTenantsAsync(request.Search, request.Page, request.PerPage, cancellationToken);
    }
}
