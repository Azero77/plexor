using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Settings;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Settings;

public interface IPaymentConfigurationRepository
{
    Task<AcademyPaymentSettings?> GetSettingsAsync(Guid tenantId, CancellationToken cancellationToken);
    Task AddSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken);
    Task UpdateSettingsAsync(AcademyPaymentSettings settings, CancellationToken cancellationToken);
    Task EnsureAcademyPayableAccountsAsync(Guid tenantId, DateTime now, CancellationToken cancellationToken);
    Task<bool> ProviderExistsAsync(ProviderName provider, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetEnabledProviderNamesAsync(CancellationToken cancellationToken);
    Task<ProviderConfiguration?> GetProviderConfigurationAsync(Guid providerAccountId, CancellationToken cancellationToken);
    Task AddProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken);
    Task UpdateProviderConfigurationAsync(ProviderConfiguration configuration, CancellationToken cancellationToken);
    Task EnsureStructuralLedgerAccountsAsync(Guid providerAccountId, ProviderName provider, string currency,
        DateTime now, CancellationToken cancellationToken);
    Task<Guid> AddAuditAsync(Guid? tenantId, Guid aggregateId, string action, string payloadJson,
        DateTime occurredAt, CancellationToken cancellationToken);
}

public sealed record UpdateAcademyPaymentSettings(Guid TenantId, bool OnlineSellingEnabled, decimal CommissionShare,
    short? RefundWindowDays, Guid ActorUserId) : ICommand<AcademyPaymentSettingsDto>, ITransactionalCommand;

public sealed class UpdateAcademyPaymentSettingsHandler(IPaymentConfigurationRepository repository, IClock clock)
    : IRequestHandler<UpdateAcademyPaymentSettings, ErrorOr<AcademyPaymentSettingsDto>>
{
    public async Task<ErrorOr<AcademyPaymentSettingsDto>> Handle(UpdateAcademyPaymentSettings request, CancellationToken cancellationToken)
    {
        var settings = await repository.GetSettingsAsync(request.TenantId, cancellationToken);
        AcademyPaymentSettings result;
        if (settings is null)
        {
            var created = AcademyPaymentSettings.CreatePolicy(Guid.NewGuid(), request.TenantId,
                request.OnlineSellingEnabled, request.CommissionShare, request.RefundWindowDays,
                request.ActorUserId, clock.Now);
            if (created.IsError) return created.Errors;
            await repository.AddSettingsAsync(created.Value, cancellationToken);
            result = created.Value;
        }
        else
        {
            var update = settings.UpdatePolicy(request.OnlineSellingEnabled, request.CommissionShare,
                request.RefundWindowDays, request.ActorUserId, clock.Now);
            if (update.IsError) return update.Errors;
            await repository.UpdateSettingsAsync(settings, cancellationToken);
            result = settings;
        }

        if (request.OnlineSellingEnabled)
            await repository.EnsureAcademyPayableAccountsAsync(request.TenantId, clock.Now, cancellationToken);

        return result.ToDto();
    }
}

public sealed record ConfigureProviderAccount(Guid Id, string ProviderName, string Environment,
    string ExternalAccountId, string Status, string CredentialSecretName, string WebhookSecretName)
    : ICommand<ProviderAccountDto>, ITransactionalCommand;

public sealed class ConfigureProviderAccountHandler(IPaymentConfigurationRepository repository, IClock clock)
    : IRequestHandler<ConfigureProviderAccount, ErrorOr<ProviderAccountDto>>
{
    public async Task<ErrorOr<ProviderAccountDto>> Handle(ConfigureProviderAccount request, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<ProviderEnvironment>(request.Environment, ignoreCase: true, out var environment))
            return Error.Validation("ProviderAccount.Environment", "Environment must be Test or Live.");
        if (!Enum.TryParse<ProviderAccountStatus>(request.Status, ignoreCase: true, out var status))
            return Error.Validation("ProviderAccount.Status", "Status must be Active, Degraded, or Disabled.");

        var provider = ProviderName.Create(request.ProviderName);
        if (provider.IsError) return provider.Errors;
        if (!await repository.ProviderExistsAsync(provider.Value, cancellationToken))
            return Error.Conflict("Provider.Disabled", "Provider is not registered and enabled in Payments.");
        var account = ProviderConfiguration.ConfigureAccount(request.Id, provider.Value, environment,
            request.ExternalAccountId, status, request.CredentialSecretName, request.WebhookSecretName, clock.Now);
        if (account.IsError) return account.Errors;
        await repository.AddProviderConfigurationAsync(account.Value, cancellationToken);
        return account.Value.ToDto();
    }
}

public sealed record SetProviderAccountStatus(Guid ProviderAccountId, string Status)
    : ICommand<ProviderAccountDto>, ITransactionalCommand;

public sealed class SetProviderAccountStatusHandler(
    IPaymentConfigurationRepository repository,
    IReconciliationStore reconciliationStore,
    IClock clock)
    : IRequestHandler<SetProviderAccountStatus, ErrorOr<ProviderAccountDto>>
{
    public async Task<ErrorOr<ProviderAccountDto>> Handle(SetProviderAccountStatus request,
        CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<ProviderAccountStatus>(request.Status, ignoreCase: true, out var status))
            return Error.Validation("ProviderAccount.Status", "Status must be Active, Degraded, or Disabled.");

        var configuration = await repository.GetProviderConfigurationAsync(request.ProviderAccountId, cancellationToken);
        if (configuration is null) return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        var hasUnresolvedCritical = status == ProviderAccountStatus.Active
            && configuration.Status != ProviderAccountStatus.Active
            && await reconciliationStore.HasUnresolvedCriticalHealthOrDriftFindingsAsync(
                configuration.Id, cancellationToken);

        var result = configuration.SetAccountStatus(status, clock.Now, hasUnresolvedCritical);
        if (result.IsError) return result.Errors;
        await repository.UpdateProviderConfigurationAsync(configuration, cancellationToken);
        return configuration.ToDto();
    }
}

public sealed record UpdateProviderAccount(
    Guid ProviderAccountId,
    string? ExternalAccountId,
    string? CredentialSecretName,
    string? WebhookSecretName,
    Guid ActorUserId) : ICommand<ProviderAccountDto>, ITransactionalCommand;

public sealed class UpdateProviderAccountHandler(
    IPaymentConfigurationRepository repository,
    IClock clock)
    : IRequestHandler<UpdateProviderAccount, ErrorOr<ProviderAccountDto>>
{
    public async Task<ErrorOr<ProviderAccountDto>> Handle(
        UpdateProviderAccount request,
        CancellationToken cancellationToken)
    {
        if (request.ExternalAccountId is null
            && request.CredentialSecretName is null
            && request.WebhookSecretName is null)
        {
            return Error.Validation(
                "ProviderAccount.NoChanges",
                "At least one field (externalAccountId, credentialSecretName, or webhookSecretName) must be provided.");
        }

        var configuration = await repository.GetProviderConfigurationAsync(request.ProviderAccountId, cancellationToken);
        if (configuration is null)
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        var previousExternalAccountId = configuration.ExternalAccountId;
        var previousCredentialSecretName = configuration.CredentialSecretName;
        var previousWebhookSecretName = configuration.WebhookSecretName;

        var result = configuration.UpdateDetails(
            request.ExternalAccountId,
            request.CredentialSecretName,
            request.WebhookSecretName,
            clock.Now);
        if (result.IsError)
            return result.Errors;

        await repository.UpdateProviderConfigurationAsync(configuration, cancellationToken);

        var changedFields = new List<string>();
        if (!string.Equals(previousCredentialSecretName, configuration.CredentialSecretName, StringComparison.Ordinal))
            changedFields.Add("credentialSecretName");
        if (!string.Equals(previousWebhookSecretName, configuration.WebhookSecretName, StringComparison.Ordinal))
            changedFields.Add("webhookSecretName");

        var auditPayload = JsonSerializer.Serialize(new
        {
            actorUserId = request.ActorUserId,
            providerAccountId = configuration.Id,
            providerName = configuration.Provider.Value,
            changedFields,
            previous = new
            {
                externalAccountId = previousExternalAccountId,
                credentialSecretName = previousCredentialSecretName,
                webhookSecretName = previousWebhookSecretName
            },
            updated = new
            {
                externalAccountId = configuration.ExternalAccountId,
                credentialSecretName = configuration.CredentialSecretName,
                webhookSecretName = configuration.WebhookSecretName
            }
        });

        await repository.AddAuditAsync(
            tenantId: null,
            aggregateId: configuration.Id,
            action: "ProviderAccountUpdated",
            payloadJson: auditPayload,
            occurredAt: clock.Now,
            cancellationToken);

        return configuration.ToDto();
    }
}

public sealed record ConfigureProviderCurrencyRoute(Guid ProviderAccountId, Guid RouteId, string IntegrationCurrency,
    string SettlementCurrency, string PresentmentMode, bool Enabled, short ShortHoldDays,
    decimal ReserveRate, short DisputeHoldDays, bool RequiresDailyReconciliation)
    : ICommand<ProviderRouteDto>, ITransactionalCommand;

public sealed class ConfigureProviderCurrencyRouteHandler(
    IPaymentConfigurationRepository repository,
    IProviderCapabilityRegistry capabilities,
    IClock clock)
    : IRequestHandler<ConfigureProviderCurrencyRoute, ErrorOr<ProviderRouteDto>>
{
    public async Task<ErrorOr<ProviderRouteDto>> Handle(ConfigureProviderCurrencyRoute request, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<PresentmentMode>(request.PresentmentMode, ignoreCase: true, out var presentmentMode))
            return Error.Validation("ProviderCurrencyRoute.PresentmentMode", "PresentmentMode must be Exact or Adaptive.");

        var configuration = await repository.GetProviderConfigurationAsync(request.ProviderAccountId, cancellationToken);
        if (configuration is null) return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        var adapterSupportsRoute = capabilities.SupportsCurrencyRoute(
            configuration.Provider,
            request.IntegrationCurrency,
            request.SettlementCurrency,
            presentmentMode);

        var route = configuration.ConfigureCurrencyRoute(request.RouteId, request.IntegrationCurrency,
            request.SettlementCurrency, presentmentMode, request.Enabled, request.ShortHoldDays,
            request.ReserveRate, request.DisputeHoldDays, request.RequiresDailyReconciliation,
            adapterSupportsRoute, clock.Now);
        if (route.IsError) return route.Errors;

        if (route.Value.IsEnabled)
        {
            var accountCurrencyValidation = await capabilities.ValidateAccountSettlementCurrencyAsync(
                configuration.Provider,
                configuration.Environment,
                configuration.ExternalAccountId,
                configuration.CredentialSecretName,
                route.Value.SettlementCurrency,
                cancellationToken);
            if (accountCurrencyValidation.IsError) return accountCurrencyValidation.Errors;
        }

        await repository.UpdateProviderConfigurationAsync(configuration, cancellationToken);

        if (route.Value.IsEnabled)
        {
            await repository.EnsureStructuralLedgerAccountsAsync(
                configuration.Id,
                configuration.Provider,
                route.Value.SettlementCurrency,
                clock.Now,
                cancellationToken);
        }

        return route.Value.ToDto();
    }
}

public sealed record DisableProviderCurrencyRoute(Guid ProviderAccountId, Guid RouteId)
    : ICommand<Success>, ITransactionalCommand;

public sealed class DisableProviderCurrencyRouteHandler(IPaymentConfigurationRepository repository, IClock clock)
    : IRequestHandler<DisableProviderCurrencyRoute, ErrorOr<Success>>
{
    public async Task<ErrorOr<Success>> Handle(DisableProviderCurrencyRoute request,
        CancellationToken cancellationToken)
    {
        var configuration = await repository.GetProviderConfigurationAsync(request.ProviderAccountId, cancellationToken);
        if (configuration is null) return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");
        var disabled = configuration.DisableCurrencyRoute(request.RouteId, clock.Now);
        if (disabled.IsError) return disabled.Errors;
        await repository.UpdateProviderConfigurationAsync(configuration, cancellationToken);
        return disabled;
    }
}

internal static class PaymentConfigurationDtoMappers
{
    public static AcademyPaymentSettingsDto ToDto(this AcademyPaymentSettings settings) => new(
        settings.Id,
        settings.TenantId,
        settings.OnlineSellingEnabled,
        settings.CommissionShare,
        settings.RefundWindowDays,
        settings.UpdatedByUserId,
        settings.CreatedAt,
        settings.UpdatedAt);

    public static ProviderAccountDto ToDto(this ProviderConfiguration account) => new(
        account.Id,
        account.Provider.Value,
        account.Environment.ToString(),
        account.ExternalAccountId,
        account.Status.ToString(),
        account.CredentialSecretName,
        account.WebhookSecretName,
        account.CreatedAt,
        account.UpdatedAt,
        account.Routes.Select(ToDto).ToArray());

    public static ProviderRouteDto ToDto(this ProviderCurrencyRoute route) => new(
        route.Id,
        route.ProviderAccountId,
        route.IntegrationCurrency,
        route.SettlementCurrency,
        route.PresentmentMode.ToString(),
        route.IsEnabled,
        route.ShortHoldDays,
        route.ReserveRate,
        route.DisputeHoldDays,
        route.RequiresDailyReconciliation);
}
