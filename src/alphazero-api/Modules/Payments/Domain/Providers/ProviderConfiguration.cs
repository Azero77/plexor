using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Payments.Domain.Providers;

public sealed class ProviderConfiguration : AggregateRoot
{
    private readonly List<ProviderCurrencyRoute> _routes = [];
    private ProviderConfiguration() { }

    private ProviderConfiguration(Guid id, ProviderName provider, ProviderEnvironment environment, string externalAccountId,
        ProviderAccountStatus status, string credentialSecretName, string webhookSecretName, DateTime createdAt, DateTime? updatedAt)
        : base(id)
    {
        Provider = provider;
        Environment = environment;
        ExternalAccountId = externalAccountId;
        Status = status;
        CredentialSecretName = credentialSecretName;
        WebhookSecretName = webhookSecretName;
        CreatedAt = createdAt;
        UpdatedAt = updatedAt;
    }

    public ProviderName Provider { get; private set; } = null!;
    public ProviderEnvironment Environment { get; private set; }
    public string ExternalAccountId { get; private set; } = null!;
    public ProviderAccountStatus Status { get; private set; }
    public string CredentialSecretName { get; private set; } = null!;
    public string WebhookSecretName { get; private set; } = null!;
    public DateTime CreatedAt { get; private set; }
    public DateTime? UpdatedAt { get; private set; }
    public IReadOnlyCollection<ProviderCurrencyRoute> Routes => _routes.AsReadOnly();
    public ProviderAccountStatus? ExpectedPreviousStatus { get; private set; }

    public static ErrorOr<ProviderConfiguration> ConfigureAccount(Guid id, ProviderName provider,
        ProviderEnvironment environment, string externalAccountId, ProviderAccountStatus status,
        string credentialSecretName, string webhookSecretName, DateTime now)
    {
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(externalAccountId) || externalAccountId.Length > 255)
            return Error.Validation("ProviderAccount.Identity", "A Provider Account id and external identity are required.");
        if (string.IsNullOrWhiteSpace(credentialSecretName) || string.IsNullOrWhiteSpace(webhookSecretName))
            return Error.Validation("ProviderAccount.SecretReference", "Secret names are required; secret values are not accepted.");

        var account = new ProviderConfiguration(id, provider, environment, externalAccountId, status,
            credentialSecretName, webhookSecretName, now, null);
        account.AddDomainEvent(new ProviderAccountConfiguredDomainEvent(id, provider.Value, environment, now));
        return account;
    }

    public static ProviderConfiguration Reconstitute(Guid id, ProviderName provider, ProviderEnvironment environment,
        string externalAccountId, ProviderAccountStatus status, string credentialSecretName, string webhookSecretName,
        IEnumerable<ProviderCurrencyRoute> routes, DateTime createdAt, DateTime? updatedAt)
    {
        var account = new ProviderConfiguration(id, provider, environment, externalAccountId, status,
            credentialSecretName, webhookSecretName, createdAt, updatedAt);
        account._routes.AddRange(routes);
        return account;
    }

    public ErrorOr<Success> SetAccountStatus(
        ProviderAccountStatus status,
        DateTime now,
        bool hasUnresolvedCriticalHealthOrDriftFindings = false)
    {
        if (Status == status) return Result.Success;
        if (Status != ProviderAccountStatus.Active
            && status == ProviderAccountStatus.Active
            && hasUnresolvedCriticalHealthOrDriftFindings)
        {
            return Error.Conflict(
                "ProviderAccount.UnresolvedCriticalFindings",
                "Cannot activate Provider Account while unresolved Critical ProviderHealth or LedgerVsProvider findings remain.");
        }

        ExpectedPreviousStatus = Status;
        Status = status;
        UpdatedAt = now;
        AddDomainEvent(new ProviderAccountStatusChangedDomainEvent(Id, status, now));
        return Result.Success;
    }

    public ErrorOr<Success> UpdateDetails(
        string? externalAccountId,
        string? credentialSecretName,
        string? webhookSecretName,
        DateTime now)
    {
        if (externalAccountId is null && credentialSecretName is null && webhookSecretName is null)
        {
            return Error.Validation(
                "ProviderAccount.NoChanges",
                "At least one field (externalAccountId, credentialSecretName, or webhookSecretName) must be provided.");
        }

        var nextExternalAccountId = ExternalAccountId;
        var nextCredentialSecretName = CredentialSecretName;
        var nextWebhookSecretName = WebhookSecretName;

        if (externalAccountId is not null)
        {
            var trimmed = externalAccountId.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 255)
            {
                return Error.Validation(
                    "ProviderAccount.Identity",
                    "ExternalAccountId must be between 1 and 255 characters.");
            }
            if (!string.Equals(trimmed, ExternalAccountId, StringComparison.Ordinal))
            {
                return Error.Conflict(
                    "ProviderAccount.IdentityImmutable",
                    "ExternalAccountId is immutable and cannot be changed on an existing Provider Account.");
            }
        }

        if (credentialSecretName is not null)
        {
            var trimmed = credentialSecretName.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 255)
            {
                return Error.Validation(
                    "ProviderAccount.SecretReference",
                    "CredentialSecretName must be a non-empty secret name of at most 255 characters; secret values are not accepted.");
            }
            nextCredentialSecretName = trimmed;
        }

        if (webhookSecretName is not null)
        {
            var trimmed = webhookSecretName.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 255)
            {
                return Error.Validation(
                    "ProviderAccount.SecretReference",
                    "WebhookSecretName must be a non-empty secret name of at most 255 characters; secret values are not accepted.");
            }
            nextWebhookSecretName = trimmed;
        }

        ExternalAccountId = nextExternalAccountId;
        CredentialSecretName = nextCredentialSecretName;
        WebhookSecretName = nextWebhookSecretName;
        UpdatedAt = now;
        AddDomainEvent(new ProviderAccountUpdatedDomainEvent(Id, now));
        return Result.Success;
    }

    public ErrorOr<ProviderCurrencyRoute> ConfigureCurrencyRoute(Guid routeId, string integrationCurrency,
        string settlementCurrency, PresentmentMode presentmentMode, bool enabled, short shortHoldDays,
        decimal reserveRate, short disputeHoldDays, bool requiresDailyReconciliation, bool adapterSupportsRoute,
        DateTime now)
    {
        var existingById = _routes.FindIndex(candidate => candidate.Id == routeId);
        if (existingById >= 0)
        {
            var current = _routes[existingById];
            if (!string.Equals(current.IntegrationCurrency, integrationCurrency, StringComparison.Ordinal)
                || !string.Equals(current.SettlementCurrency, settlementCurrency, StringComparison.Ordinal)
                || current.PresentmentMode != presentmentMode)
            {
                return Error.Conflict(
                    "ProviderCurrencyRoute.IdentityImmutable",
                    "Provider currency route identity (integration currency, settlement currency, and presentment mode) is immutable.");
            }
        }
        else if (_routes.Any(candidate =>
                     string.Equals(candidate.IntegrationCurrency, integrationCurrency, StringComparison.Ordinal)))
        {
            return Error.Conflict(
                "ProviderCurrencyRoute.AlreadyExists",
                "A provider currency route for this integration currency already exists on this provider account.");
        }

        var route = ProviderCurrencyRoute.Create(routeId, Id, integrationCurrency, settlementCurrency, presentmentMode,
            enabled, shortHoldDays, reserveRate, disputeHoldDays, requiresDailyReconciliation, adapterSupportsRoute,
            Provider);
        if (route.IsError) return route.Errors;

        if (existingById >= 0) _routes[existingById] = route.Value;
        else _routes.Add(route.Value);
        UpdatedAt = now;
        AddDomainEvent(new ProviderCurrencyRouteConfiguredDomainEvent(routeId, Id, integrationCurrency, settlementCurrency, now));
        return route.Value;
    }

    public ErrorOr<Success> DisableCurrencyRoute(Guid routeId, DateTime now)
    {
        var index = _routes.FindIndex(route => route.Id == routeId);
        if (index < 0) return Error.NotFound("ProviderCurrencyRoute.NotFound", "Provider Currency Route was not found.");
        if (!_routes[index].IsEnabled) return Result.Success;
        _routes[index] = _routes[index] with { IsEnabled = false };
        UpdatedAt = now;
        AddDomainEvent(new ProviderCurrencyRouteDisabledDomainEvent(routeId, Id, now));
        return Result.Success;
    }
}

public sealed record ProviderCurrencyRoute(Guid Id, Guid ProviderAccountId, string IntegrationCurrency,
    string SettlementCurrency, PresentmentMode PresentmentMode, bool IsEnabled, short ShortHoldDays,
    decimal ReserveRate, short DisputeHoldDays, bool RequiresDailyReconciliation)
{
    public static ErrorOr<ProviderCurrencyRoute> Create(Guid id, Guid providerAccountId, string integrationCurrency,
        string settlementCurrency, PresentmentMode presentmentMode, bool isEnabled, short shortHoldDays,
        decimal reserveRate, short disputeHoldDays, bool requiresDailyReconciliation, bool adapterSupportsRoute,
        ProviderName? provider = null)
    {
        if (id == Guid.Empty || providerAccountId == Guid.Empty)
            return Error.Validation("ProviderCurrencyRoute.Identity", "Route and Provider Account ids are required.");
        if (integrationCurrency.Length != 3 || settlementCurrency.Length != 3
            || integrationCurrency != integrationCurrency.ToUpperInvariant()
            || settlementCurrency != settlementCurrency.ToUpperInvariant())
            return Error.Validation("ProviderCurrencyRoute.Currency", "Route currencies must be uppercase ISO codes.");
        if (integrationCurrency != settlementCurrency)
            return Error.Validation("ProviderCurrencyRoute.SettlementCurrency", "Integration and settlement currency must match.");
        if (shortHoldDays < 0 || disputeHoldDays < 0 || reserveRate is < 0 or > 1)
            return Error.Validation("ProviderCurrencyRoute.Risk", "Route risk values are outside the supported range.");
        if (disputeHoldDays < shortHoldDays)
            return Error.Validation("ProviderCurrencyRoute.HoldOrder",
                "DisputeHoldDays must be greater than or equal to ShortHoldDays.");
        if (string.Equals(provider?.Value, "sham-cash", StringComparison.Ordinal)
            && (shortHoldDays != 0 || reserveRate != 0m || disputeHoldDays != 0))
            return Error.Validation("ProviderCurrencyRoute.ShamCashRisk",
                "ShamCash routes must enforce ShortHoldDays = 0, ReserveRate = 0, and DisputeHoldDays = 0.");
        if (string.Equals(provider?.Value, "stripe", StringComparison.Ordinal)
            && presentmentMode != PresentmentMode.Adaptive)
            return Error.Conflict("ProviderCurrencyRoute.PresentmentModeUnsupported",
                "Stripe currency routes support only Adaptive presentment mode in MVP.");
        if (string.Equals(provider?.Value, "stripe", StringComparison.Ordinal)
            && (shortHoldDays < 14 || reserveRate < 0.10m || disputeHoldDays < 120))
            return Error.Validation("ProviderCurrencyRoute.StripeRisk",
                "Stripe routes must enforce ShortHoldDays >= 14, ReserveRate >= 0.10, and DisputeHoldDays >= 120.");
        if (isEnabled && !adapterSupportsRoute)
            return Error.Conflict("ProviderCurrencyRoute.Capability", "An enabled route must be supported by a registered adapter capability.");
        return new ProviderCurrencyRoute(id, providerAccountId, integrationCurrency, settlementCurrency,
            presentmentMode, isEnabled, shortHoldDays, reserveRate, disputeHoldDays, requiresDailyReconciliation);
    }

    /// <summary>Hydrates persisted routes without re-running creation-time risk-floor exceptions.</summary>
    public static ProviderCurrencyRoute Reconstitute(Guid id, Guid providerAccountId, string integrationCurrency,
        string settlementCurrency, PresentmentMode presentmentMode, bool isEnabled, short shortHoldDays,
        decimal reserveRate, short disputeHoldDays, bool requiresDailyReconciliation) =>
        new(id, providerAccountId, integrationCurrency, settlementCurrency, presentmentMode, isEnabled,
            shortHoldDays, reserveRate, disputeHoldDays, requiresDailyReconciliation);
}

public sealed record ProviderAccountConfiguredDomainEvent(Guid ProviderAccountId, string ProviderName,
    ProviderEnvironment Environment, DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record ProviderAccountStatusChangedDomainEvent(Guid ProviderAccountId, ProviderAccountStatus Status,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record ProviderAccountUpdatedDomainEvent(Guid ProviderAccountId, DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record ProviderCurrencyRouteConfiguredDomainEvent(Guid RouteId, Guid ProviderAccountId,
    string IntegrationCurrency, string SettlementCurrency, DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}

public sealed record ProviderCurrencyRouteDisabledDomainEvent(Guid RouteId, Guid ProviderAccountId,
    DateTime OccurredAt) : IDomainEvent
{
    public Guid Id { get; } = Guid.NewGuid();
    public DateTime OccuredOn => OccurredAt;
}
