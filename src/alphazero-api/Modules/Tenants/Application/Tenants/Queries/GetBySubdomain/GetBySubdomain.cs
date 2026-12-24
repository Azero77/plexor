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

public sealed class GetTenantBySubdomainQueryHandler(ITenantRepository tenantRepository) : IRequestHandler<GetTenantBySubdomainQuery, ErrorOr<TenantDto>>
{
    public async Task<ErrorOr<TenantDto>> Handle(GetTenantBySubdomainQuery request, CancellationToken cancellationToken)
    {
        var normalizedSubdomain = request.Subdomain!.Trim().ToLowerInvariant();
        var tenant = await tenantRepository.GetBySubdomainAsync(normalizedSubdomain, cancellationToken);
        
        if (tenant is null) 
            return Error.NotFound("Tenant.NotFound", $"No academy found for subdomain '{normalizedSubdomain}'.");

        return new TenantDto(
            tenant.Id,
            tenant.Name,
            tenant.Subdomain,
            tenant.Branding.LogoUrl,
            tenant.Branding.PrimaryColor,
            tenant.Branding.SecondaryColor,
            tenant.Branding.DarkModeLogoUrl,
            tenant.Branding.FaviconUrl,
            tenant.Status.ToString(),
            tenant.CreatedAt);
    }
}
