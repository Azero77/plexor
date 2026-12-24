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
            .NotEmpty()
            .MaximumLength(Tenant.MaxSubdomainLength)
            .Must(s => s is not null && Tenant.IsValidSubdomainFormat(s))
            .When(x => !string.IsNullOrWhiteSpace(x.Subdomain), ApplyConditionTo.CurrentValidator)
            .WithMessage(Tenant.SubdomainErrorMessage);

        RuleFor(x => x.PrimaryColor)
            .Matches(TenantBranding.HexColorPattern)
            .When(x => !string.IsNullOrWhiteSpace(x.PrimaryColor))
            .WithMessage(TenantBranding.PrimaryColorErrorMessage);

        RuleFor(x => x.SecondaryColor)
            .Matches(TenantBranding.HexColorPattern)
            .When(x => !string.IsNullOrWhiteSpace(x.SecondaryColor))
            .WithMessage(TenantBranding.SecondaryColorErrorMessage);

        RuleFor(x => x.LogoUrl).MaximumLength(TenantBranding.MaxUrlLength).IsValidUrl();
        RuleFor(x => x.DarkModeLogoUrl).MaximumLength(TenantBranding.MaxUrlLength).IsValidUrl();
        RuleFor(x => x.FaviconUrl).MaximumLength(TenantBranding.MaxUrlLength).IsValidUrl();
    }
}

public sealed class CreateTenantCommandHandler(
    ITenantRepository tenantRepository,
    ILogger<CreateTenantCommandHandler> logger) : IRequestHandler<CreateTenantCommand, ErrorOr<Guid>>
{
    public async Task<ErrorOr<Guid>> Handle(CreateTenantCommand request, CancellationToken cancellationToken)
    {
        var normalizedSubdomain = request.Subdomain.Trim().ToLowerInvariant();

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
