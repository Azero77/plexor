using ErrorOr;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

public sealed class StripeOptions
{
    public const string SectionName = "Payments:Stripe";

    public string? SuccessUrl { get; set; }
    public string? CancelUrl { get; set; }
    public string[] SupportedSettlementCurrencies { get; set; } = ["USD", "EUR", "GBP"];
    public int WebhookToleranceSeconds { get; set; } = 300;
    public int MaxNetworkRetries { get; set; } = 2;
    public bool EnableBackgroundSync { get; set; } = true;
    public TimeSpan SyncInterval { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan ReconciliationOverlapWindow { get; set; } = TimeSpan.FromMinutes(15);
    public TimeSpan InitialReconciliationLookback { get; set; } = TimeSpan.FromHours(24);
    public int ReconciliationPageLimit { get; set; } = 100;
    public int MaxStaleSessionChecks { get; set; } = 20;

    public IReadOnlySet<string> GetNormalizedSupportedCurrencies()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in SupportedSettlementCurrencies)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            set.Add(raw.Trim().ToUpperInvariant());
        }
        return set;
    }

    public ErrorOr<Success> ValidateCheckoutUrls()
    {
        if (!IsValidHttpUrl(SuccessUrl) || !SuccessUrl!.Contains("{CHECKOUT_SESSION_ID}", StringComparison.Ordinal))
        {
            return Error.Conflict(
                "Checkout.StripeConfigurationInvalid",
                "Payments:Stripe:SuccessUrl must be an absolute HTTP(S) URL containing '{CHECKOUT_SESSION_ID}'.");
        }

        if (!IsValidHttpUrl(CancelUrl))
        {
            return Error.Conflict(
                "Checkout.StripeConfigurationInvalid",
                "Payments:Stripe:CancelUrl must be an absolute HTTP(S) URL.");
        }

        return Result.Success;
    }

    private static bool IsValidHttpUrl(string? raw) =>
        !string.IsNullOrWhiteSpace(raw)
        && Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
