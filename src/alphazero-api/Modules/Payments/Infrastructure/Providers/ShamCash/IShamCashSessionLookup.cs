using AlphaZero.Modules.Payments.Domain.Providers;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed record ShamCashAccountSnapshot(
    Guid ProviderAccountId,
    string ExternalAccountId,
    ProviderEnvironment Environment,
    string CredentialSecretName,
    string WebhookSecretName,
    ProviderAccountStatus Status = ProviderAccountStatus.Active,
    IReadOnlyList<string>? EnabledCurrencies = null);

public sealed record ShamCashSessionCandidate(
    Guid SessionId,
    Guid ProviderAccountId,
    string? ExternalCheckoutId,
    string Status,
    DateTime CreatedAtUtc,
    decimal LockedAmount,
    string LockedCurrency,
    string RouteIntegrationCurrency,
    PresentmentMode PresentmentMode,
    string? FundingExternalTransactionId,
    string? RouteSettlementCurrency = null)
{
    public string EffectiveSettlementCurrency => RouteSettlementCurrency ?? RouteIntegrationCurrency;
}

public interface IShamCashSessionLookup
{
    Task<IReadOnlyList<ShamCashAccountSnapshot>> GetShamCashAccountsAsync(CancellationToken cancellationToken);

    Task<ShamCashSessionCandidate?> FindSessionByOrderOrExternalIdAsync(
        Guid providerAccountId,
        Guid? orderSessionId,
        string? externalCheckoutId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ShamCashSessionCandidate>> FindCandidateSessionsInWindowAsync(
        Guid providerAccountId,
        DateTime windowStartUtc,
        DateTime windowEndUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ShamCashSessionCandidate>> FindStalePendingSessionsAsync(
        Guid providerAccountId,
        DateTime createdBeforeUtc,
        int limit,
        CancellationToken cancellationToken);
}
