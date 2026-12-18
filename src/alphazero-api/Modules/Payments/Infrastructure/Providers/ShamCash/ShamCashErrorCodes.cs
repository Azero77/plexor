using AlphaZero.Modules.Payments.Domain.Reconciliation;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public static class ShamCashErrorCodes
{
    public const string AuthenticationFailed = "ShamCash.AuthenticationFailed";
    public const string SessionExpired = "ShamCash.SHAMCASH_SESSION_EXPIRED";
    public const string SubscriptionUnavailable = "ShamCash.SUBSCRIPTION_UNAVAILABLE";
    public const string PaidSubscriptionRequired = "ShamCash.PAID_SUBSCRIPTION_REQUIRED";
    public const string ReceiverAddressUnavailable = "ShamCash.RECEIVER_ADDRESS_UNAVAILABLE";
    public const string RateLimited = "ShamCash.RateLimited";
    public const string TransientUnavailable = "ShamCash.TransientUnavailable";
    public const string Timeout = "ShamCash.Timeout";
    public const string CircuitOpen = "ShamCash.CircuitOpen";
    public const string InvalidResponse = "ShamCash.InvalidResponse";
    public const string ProviderError = "ShamCash.ProviderError";
    public const string InvoiceNotFound = "ShamCash.InvoiceNotFound";
    public const string NoteHmacSecretMissing = "ShamCash.NoteHmacSecretMissing";
    public const string NoteHmacSecretNotIsolated = "ShamCash.NoteHmacSecretNotIsolated";

    public const string ContractValidationError = "Checkout.ProviderContract.ValidationError";
    public const string ContractPaymentNoteInUse = "Checkout.ProviderContract.PaymentNoteInUse";
    public const string ContractIdempotencyConflict = "Checkout.ProviderContract.IdempotencyConflict";

    public const string WireValidationError = "VALIDATION_ERROR";
    public const string WirePaymentNoteInUse = "PAYMENT_NOTE_IN_USE";
    public const string WireIdempotencyConflict = "IDEMPOTENCY_CONFLICT";
    public const string WireInvoiceNotFound = "INVOICE_NOT_FOUND";
    public const string WireAuthInvalid = "AUTH_INVALID";
    public const string WireAuthMissing = "AUTH_MISSING";
    public const string WireSessionExpired = "SHAMCASH_SESSION_EXPIRED";
    public const string WireSubscriptionUnavailable = "SUBSCRIPTION_UNAVAILABLE";
    public const string WirePaidSubscriptionRequired = "PAID_SUBSCRIPTION_REQUIRED";
    public const string WireReceiverAddressUnavailable = "RECEIVER_ADDRESS_UNAVAILABLE";
    public const string WireRateLimitExceeded = "RATE_LIMIT_EXCEEDED";
    public const string WireFetchFailed = "FETCH_FAILED";
    public const string WireUpstreamUnavailable = "UPSTREAM_UNAVAILABLE";
    public const string WireInternalError = "INTERNAL_ERROR";

    public static string FromWireCode(string code) => $"ShamCash.{code}";

    public static ProviderUpstreamSignal ToUpstreamSignal(string errorCode)
    {
        var normalized = errorCode.Trim();
        return normalized switch
        {
            AuthenticationFailed or "ShamCash.AUTH_INVALID" or WireAuthInvalid or WireAuthMissing =>
                ProviderUpstreamSignal.AuthenticationFailed,
            SessionExpired or WireSessionExpired =>
                ProviderUpstreamSignal.SessionExpired,
            SubscriptionUnavailable or WireSubscriptionUnavailable =>
                ProviderUpstreamSignal.SubscriptionUnavailable,
            PaidSubscriptionRequired or WirePaidSubscriptionRequired =>
                ProviderUpstreamSignal.PaidSubscriptionRequired,
            ReceiverAddressUnavailable or WireReceiverAddressUnavailable =>
                ProviderUpstreamSignal.ReceiverAddressUnavailable,
            RateLimited or WireRateLimitExceeded =>
                ProviderUpstreamSignal.RateLimited,
            TransientUnavailable or WireFetchFailed or WireUpstreamUnavailable or WireInternalError =>
                ProviderUpstreamSignal.TransientUnavailable,
            Timeout => ProviderUpstreamSignal.Timeout,
            CircuitOpen => ProviderUpstreamSignal.CircuitOpen,
            InvalidResponse => ProviderUpstreamSignal.InvalidResponse,
            InvoiceNotFound or WireInvoiceNotFound => ProviderUpstreamSignal.NotFound,
            ContractValidationError or ContractPaymentNoteInUse or ContractIdempotencyConflict
                or WireValidationError or WirePaymentNoteInUse or WireIdempotencyConflict =>
                ProviderUpstreamSignal.ContractRejected,
            _ => ProviderUpstreamSignal.Unknown
        };
    }
}
