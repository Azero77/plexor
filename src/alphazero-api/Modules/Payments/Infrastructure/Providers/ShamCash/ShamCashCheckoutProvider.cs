using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Providers;
using ErrorOr;
using Microsoft.Extensions.Logging;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;

public sealed class ShamCashCheckoutProvider(
    ShamCashApiClient apiClient,
    IPaymentSecretResolver secretResolver,
    ShamCashOptions options,
    ILogger<ShamCashCheckoutProvider> logger) : ICheckoutProvider
{
    public const int InvoiceExpiryMinutes = 30;
    public string ProviderName => "sham-cash";

    public bool SupportsCurrencyRoute(
        string integrationCurrency,
        string settlementCurrency,
        PresentmentMode presentmentMode) =>
        presentmentMode == PresentmentMode.Exact
        && string.Equals(integrationCurrency, settlementCurrency, StringComparison.Ordinal)
        && integrationCurrency is "SYP" or "USD";

    public async Task<ErrorOr<HostedCheckoutResult>> CreateHostedCheckoutAsync(
        HostedCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        if (!SupportsCurrencyRoute(request.IntegrationCurrency, request.SettlementCurrency, request.PresentmentMode))
        {
            return Error.Conflict("Checkout.RouteUnavailable",
                "ShamCash supports only exact SYP and USD routes.");
        }

        var noteSecretName = options.ResolveNoteHmacSecretName(request.ProviderAccountId, request.ExternalAccountId);
        if (string.IsNullOrWhiteSpace(noteSecretName))
        {
            logger.LogWarning("ShamCash NoteHmacSecretName is not configured for ProviderAccount {ProviderAccountId}.",
                request.ProviderAccountId);
            return Error.Conflict(ShamCashErrorCodes.NoteHmacSecretMissing,
                "ShamCash payment note HMAC secret is not configured.");
        }

        if (string.Equals(noteSecretName, request.CredentialSecretName, StringComparison.Ordinal))
        {
            logger.LogWarning("ShamCash NoteHmacSecretName must be isolated from CredentialSecretName.");
            return Error.Conflict(ShamCashErrorCodes.NoteHmacSecretNotIsolated,
                "ShamCash payment note HMAC secret must be isolated from API credentials.");
        }

        var noteSecret = await secretResolver.ResolveAsync(noteSecretName, bypassCache: false, cancellationToken);
        if (noteSecret.IsError)
            return noteSecret.Errors;

        var paymentNote = ShamCashPaymentNoteGenerator.Generate(noteSecret.Value, request.CheckoutSessionId);

        ErrorOr<ShamCashInvoiceDto> invoiceResult;
        if (!string.IsNullOrWhiteSpace(request.ExistingExternalCheckoutId))
        {
            invoiceResult = await apiClient.GetInvoiceAsync(
                request.CredentialSecretName,
                request.ExternalAccountId,
                request.ExistingExternalCheckoutId,
                cancellationToken);

            if (invoiceResult.IsError && invoiceResult.FirstError.Code == ShamCashErrorCodes.InvoiceNotFound)
            {
                return new HostedCheckoutResult(
                    request.ExistingExternalCheckoutId,
                    string.Empty,
                    null,
                    new ProviderCheckoutMetadata(paymentNote, request.ExternalAccountId, null),
                    IsExpiredAtProvider: true);
            }
        }
        else
        {
            var payload = new ShamCashCreateInvoiceRequest
            {
                AccountId = request.ExternalAccountId,
                PaymentNote = paymentNote,
                Amount = ShamCashJson.FormatAmount(request.LockedPrice.Amount),
                Currency = request.LockedPrice.Currency,
                ExpiresInMinutes = InvoiceExpiryMinutes,
                Hosted = true,
                OrderId = request.CheckoutSessionId.ToString("D")
            };

            invoiceResult = await apiClient.CreateInvoiceAsync(
                request.CredentialSecretName,
                request.ExternalAccountId,
                payload,
                request.CheckoutSessionId,
                cancellationToken);
        }

        if (invoiceResult.IsError)
            return invoiceResult.Errors;

        var invoice = invoiceResult.Value;
        var isUnpaidClosed = invoice.Status.Equals("expired", StringComparison.OrdinalIgnoreCase)
                             || (invoice.Status.Equals("cancelled", StringComparison.OrdinalIgnoreCase)
                                 && invoice.Payment is null
                                 && string.IsNullOrWhiteSpace(invoice.PaymentResult));

        if (!isUnpaidClosed && invoice.Status.Equals("completed", StringComparison.OrdinalIgnoreCase))
        {
            return Error.Conflict("Checkout.InvoiceAlreadyClosed",
                "This ShamCash invoice has already received a payment and is awaiting confirmation.");
        }

        var action = string.IsNullOrWhiteSpace(request.ExistingExternalCheckoutId) ? "created" : "reused";
        logger.LogInformation(
            "ShamCash invoice {Action} for SessionId {SessionId}: InvoiceId {InvoiceId}, Currency {Currency}.",
            action, request.CheckoutSessionId, invoice.InvoiceId, request.LockedPrice.Currency);

        return new HostedCheckoutResult(
            invoice.InvoiceId,
            invoice.PaymentUrl ?? string.Empty,
            invoice.ExpiresAt.UtcDateTime,
            new ProviderCheckoutMetadata(
                invoice.PaymentNote ?? paymentNote,
                invoice.ReceiverAddress,
                invoice.ReceiverName),
            IsExpiredAtProvider: isUnpaidClosed);
    }
}
