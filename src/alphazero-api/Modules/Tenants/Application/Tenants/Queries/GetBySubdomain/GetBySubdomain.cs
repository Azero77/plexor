using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Domain;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Queries.GetBySubdomain;

public record GetTenantBySubdomainQuery(string? Subdomain) : IRequest<ErrorOr<TenantDto>>;

public sealed class GetTenantBySubdomainQueryValidator : AbstractValidator<GetTenantBySubdomainQuery>
{
    public GetTenantBySubdomainQueryValidator()
    {
        RuleFor(x => x.Subdomain)
            .NotEmpty()
            .MaximumLength(Tenant.MaxSubdomainLength)
            .Must(s => s is not null && Tenant.IsValidSubdomainFormat(s))
            .When(x => !string.IsNullOrWhiteSpace(x.Subdomain), ApplyConditionTo.CurrentValidator)
            .WithMessage(Tenant.SubdomainErrorMessage);
    }
}

public sealed class GetTenantBySubdomainQueryHandler(ITenantQueryService tenantQueryService) : IRequestHandler<GetTenantBySubdomainQuery, ErrorOr<TenantDto>>
{
    public async Task<ErrorOr<TenantDto>> Handle(GetTenantBySubdomainQuery request, CancellationToken cancellationToken)
    {
        var normalizedSubdomain = request.Subdomain!.Trim().ToLowerInvariant();
        var tenant = await tenantQueryService.GetBySubdomainAsync(normalizedSubdomain, cancellationToken);
        
        if (tenant is null || string.Equals(tenant.Status, nameof(TenantStatus.Deactivated), StringComparison.Ordinal)) 
            return Error.NotFound("Tenant.NotFound", $"No academy found for subdomain '{normalizedSubdomain}'.");

        return tenant;
    }
}
