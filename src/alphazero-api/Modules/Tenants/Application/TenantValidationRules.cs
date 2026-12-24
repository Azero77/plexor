using System.Text.RegularExpressions;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Application;
using FluentValidation;

namespace AlphaZero.Modules.Tenants.Application;

/// <summary>
/// Shared FluentValidation rules for tenant subdomain and branding inputs.
/// </summary>
public static class TenantValidationRules
{
    public static IRuleBuilderOptions<T, string?> ValidSubdomain<T>(this IRuleBuilder<T, string?> rule) =>
        rule
            .NotEmpty()
            .Must(s => string.IsNullOrWhiteSpace(s) || Tenant.NormalizeSubdomain(s).Length <= Tenant.MaxSubdomainLength)
            .WithMessage($"Subdomain must not exceed {Tenant.MaxSubdomainLength} characters.")
            .Must(s => string.IsNullOrWhiteSpace(s) || Tenant.IsValidSubdomainFormat(s))
            .WithMessage(Tenant.SubdomainErrorMessage);

    public static IRuleBuilderOptions<T, string?> NotReservedSubdomain<T>(this IRuleBuilder<T, string?> rule) =>
        rule
            .Must(s => !ReservedSubdomains.IsReserved(s))
            .WithErrorCode(ReservedSubdomains.ErrorCode)
            .WithMessage((_, s) => $"The subdomain '{(s is null ? string.Empty : Tenant.NormalizeSubdomain(s))}' is reserved.");

    public static IRuleBuilderOptions<T, string?> ValidHexColor<T>(this IRuleBuilder<T, string?> rule, string errorMessage) =>
        rule
            .Must(c => string.IsNullOrWhiteSpace(c) || Regex.IsMatch(c, TenantBranding.HexColorPattern))
            .WithMessage(errorMessage);

    public static IRuleBuilderOptions<T, string?> ValidBrandingUrl<T>(this IRuleBuilder<T, string?> rule) =>
        rule
            .MaximumLength(TenantBranding.MaxUrlLength)
            .IsValidUrl();
}
