using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Commands.CreateTenant;

public record CreateTenantCommand(
    string Name,
    string Subdomain,
    string? LogoUrl = null,
    string? PrimaryColor = null,
    string? SecondaryColor = null,
    string? DarkModeLogoUrl = null,
    string? FaviconUrl = null) : ICommand<Guid>;

public sealed class CreateTenantCommandValidator : AbstractValidator<CreateTenantCommand>
{
    public CreateTenantCommandValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(256);
        RuleFor(x => x.Subdomain)
            .ValidSubdomain()
            .Must(s => !ReservedSubdomains.IsReserved(s))
            .WithErrorCode(ReservedSubdomains.ErrorCode)
            .WithMessage(x => $"The subdomain '{Tenant.NormalizeSubdomain(x.Subdomain)}' is reserved.");

        RuleFor(x => x.PrimaryColor).ValidHexColor(TenantBranding.PrimaryColorErrorMessage);
        RuleFor(x => x.SecondaryColor).ValidHexColor(TenantBranding.SecondaryColorErrorMessage);

        RuleFor(x => x.LogoUrl).ValidBrandingUrl();
        RuleFor(x => x.DarkModeLogoUrl).ValidBrandingUrl();
        RuleFor(x => x.FaviconUrl).ValidBrandingUrl();
    }
}

public sealed class CreateTenantCommandHandler(
    ITenantRepository tenantRepository,
    ILogger<CreateTenantCommandHandler> logger) : IRequestHandler<CreateTenantCommand, ErrorOr<Guid>>
{
    public async Task<ErrorOr<Guid>> Handle(CreateTenantCommand request, CancellationToken cancellationToken)
    {
        var normalizedSubdomain = Tenant.NormalizeSubdomain(request.Subdomain);

        if (!await tenantRepository.IsSubdomainUniqueAsync(normalizedSubdomain, cancellationToken))
        {
            return Error.Conflict("Tenant.SubdomainNotUnique", $"The subdomain '{normalizedSubdomain}' is already in use.");
        }

        var brandingResult = TenantBranding.Create(
            request.PrimaryColor,
            request.SecondaryColor,
            request.LogoUrl,
            request.DarkModeLogoUrl,
            request.FaviconUrl);

        if (brandingResult.IsError)
        {
            return brandingResult.Errors;
        }

        var tenant = Tenant.Create(
            request.Name,
            normalizedSubdomain,
            brandingResult.Value);

        tenantRepository.Add(tenant);
        
        logger.LogInformation("New tenant created: {TenantName} ({Subdomain}) with ID {TenantId}.", 
            tenant.Name, tenant.Subdomain, tenant.Id);

        return tenant.Id;
    }
}
