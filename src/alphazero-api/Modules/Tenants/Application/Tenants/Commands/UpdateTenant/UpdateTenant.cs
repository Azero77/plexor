using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Application;
using ErrorOr;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Tenants.Application.Tenants.Commands.UpdateTenant;

public record UpdateTenantCommand(
    Guid Id,
    string Name,
    string? PrimaryColor,
    string? SecondaryColor,
    string? LogoUrl,
    string? DarkModeLogoUrl,
    string? FaviconUrl) : ICommand<Success>;

public sealed class UpdateTenantCommandValidator : AbstractValidator<UpdateTenantCommand>
{
    public UpdateTenantCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(256);

        RuleFor(x => x.PrimaryColor)
            .Matches(TenantBranding.HexColorPattern)
            .When(x => !string.IsNullOrWhiteSpace(x.PrimaryColor))
            .WithMessage(TenantBranding.PrimaryColorErrorMessage);

        RuleFor(x => x.SecondaryColor)
            .Matches(TenantBranding.HexColorPattern)
            .When(x => !string.IsNullOrWhiteSpace(x.SecondaryColor))
            .WithMessage(TenantBranding.SecondaryColorErrorMessage);

        RuleFor(x => x.LogoUrl)
            .MaximumLength(TenantBranding.MaxUrlLength)
            .IsValidUrl();

        RuleFor(x => x.DarkModeLogoUrl)
            .MaximumLength(TenantBranding.MaxUrlLength)
            .IsValidUrl();

        RuleFor(x => x.FaviconUrl)
            .MaximumLength(TenantBranding.MaxUrlLength)
            .IsValidUrl();
    }
}

public sealed class UpdateTenantCommandHandler(
    ITenantRepository tenantRepository,
    ILogger<UpdateTenantCommandHandler> logger) : IRequestHandler<UpdateTenantCommand, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(UpdateTenantCommand request, CancellationToken cancellationToken)
    {
        var tenant = await tenantRepository.GetById(request.Id, cancellationToken);
        if (tenant is null) return Error.NotFound("Tenant.NotFound", "Tenant not found.");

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

        tenant.UpdateDetails(request.Name);
        tenant.UpdateBranding(brandingResult.Value);

        tenantRepository.Update(tenant);
        
        logger.LogInformation("Tenant {TenantId} branding and details updated.", tenant.Id);

        return Result.Success;
    }
}
