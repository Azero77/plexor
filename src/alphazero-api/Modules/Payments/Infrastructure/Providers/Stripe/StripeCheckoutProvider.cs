using AlphaZero.Modules.Payments.Application.Checkout;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Providers;
using ErrorOr;
using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Checkout;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

internal sealed class StripeCheckoutProvider(
    IPaymentSecretResolver secretResolver,
    IStripeClientFactory clientFactory,
    StripeOptions options,
    ILogger<StripeCheckoutProvider> logger) : ICheckoutProvider
{
    public string ProviderName => "stripe";

    public bool SupportsCurrencyRoute(
        string integrationCurrency,
        string settlementCurrency,
        PresentmentMode presentmentMode)
    {
        if (!string.Equals(integrationCurrency, settlementCurrency, StringComparison.Ordinal))
            return false;
        if (presentmentMode is not (PresentmentMode.Exact or PresentmentMode.Adaptive))
            return false;

        return options.GetNormalizedSupportedCurrencies().Contains(settlementCurrency);
    }

    public async Task<ErrorOr<HostedCheckoutResult>> CreateHostedCheckoutAsync(
        HostedCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        if (!SupportsCurrencyRoute(request.IntegrationCurrency, request.SettlementCurrency, request.PresentmentMode))
        {
            return Error.Conflict("Checkout.RouteUnavailable",
                $"Stripe does not support route '{request.IntegrationCurrency} -> {request.SettlementCurrency}' ({request.PresentmentMode}).");
        }

        var urlValidation = options.ValidateCheckoutUrls();
        if (urlValidation.IsError)
            return urlValidation.Errors;

        var apiKey = await secretResolver.ResolveAsync(
            request.CredentialSecretName,
            bypassCache: false,
            cancellationToken);
        if (apiKey.IsError)
            return apiKey.Errors;

        var client = clientFactory.Create(apiKey.Value);
        var sessionService = new SessionService(client);

        try
        {
            if (!string.IsNullOrWhiteSpace(request.ExistingExternalCheckoutId))
            {
                var existing = await sessionService.GetAsync(
                    request.ExistingExternalCheckoutId,
                    cancellationToken: cancellationToken);

                return MapRetrievedSession(existing, request.CheckoutSessionId);
            }

            var unitAmount = StripeMoneyConverter.ToMinorUnits(request.LockedPrice.Amount, request.LockedPrice.Currency);
            if (unitAmount.IsError)
                return unitAmount.Errors;

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["checkout_session_id"] = request.CheckoutSessionId.ToString("D")
            };
            if (request.TenantId is { } tenantId && tenantId != Guid.Empty)
                metadata["tenant_id"] = tenantId.ToString("D");
            if (request.UserId is { } userId && userId != Guid.Empty)
                metadata["user_id"] = userId.ToString("D");
            if (request.ProductId is { } productId && productId != Guid.Empty)
                metadata["product_id"] = productId.ToString("D");
            if (request.PriceId is { } priceId && priceId != Guid.Empty)
                metadata["price_id"] = priceId.ToString("D");

            var createOptions = new SessionCreateOptions
            {
                Mode = "payment",
                ClientReferenceId = request.CheckoutSessionId.ToString("D"),
                SuccessUrl = options.SuccessUrl!,
                CancelUrl = options.CancelUrl!,
                AdaptivePricing = new SessionAdaptivePricingOptions
                {
                    Enabled = request.PresentmentMode == PresentmentMode.Adaptive
                },
                LineItems =
                [
                    new SessionLineItemOptions
                    {
                        Quantity = 1,
                        PriceData = new SessionLineItemPriceDataOptions
                        {
                            Currency = request.LockedPrice.Currency.ToLowerInvariant(),
                            UnitAmount = unitAmount.Value,
                            ProductData = new SessionLineItemPriceDataProductDataOptions
                            {
                                Name = request.ProductTitle
                            }
                        }
                    }
                ],
                Metadata = metadata
            };

            var requestOptions = new RequestOptions
            {
                IdempotencyKey = request.CheckoutSessionId.ToString("D")
            };

            var created = await sessionService.CreateAsync(createOptions, requestOptions, cancellationToken);
            var isExpired = string.Equals(created.Status, "expired", StringComparison.OrdinalIgnoreCase);

            logger.LogInformation(
                "Stripe checkout session created for SessionId {SessionId}: ExternalId {ExternalId}, Currency {Currency}, Adaptive {Adaptive}.",
                request.CheckoutSessionId, created.Id, request.LockedPrice.Currency,
                request.PresentmentMode == PresentmentMode.Adaptive);

            return new HostedCheckoutResult(
                created.Id,
                created.Url ?? string.Empty,
                created.ExpiresAt,
                new ProviderCheckoutMetadata(),
                IsExpiredAtProvider: isExpired);
        }
        catch (StripeException ex)
        {
            return MapStripeException(ex, request.CheckoutSessionId);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Transient HTTP failure calling Stripe Checkout for SessionId {SessionId}.",
                request.CheckoutSessionId);
            return Error.Conflict("Checkout.ProviderTransient", "Stripe checkout request failed transiently.");
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Stripe Checkout request timed out for SessionId {SessionId}.",
                request.CheckoutSessionId);
            return Error.Conflict("Checkout.ProviderTransient", "Stripe checkout request timed out.");
        }
    }

    private ErrorOr<HostedCheckoutResult> MapRetrievedSession(Session session, Guid checkoutSessionId)
    {
        if (string.Equals(session.Status, "complete", StringComparison.OrdinalIgnoreCase))
        {
            logger.LogInformation(
                "Stripe checkout session {ExternalId} for local SessionId {SessionId} is already complete.",
                session.Id, checkoutSessionId);
            return Error.Conflict(
                "Checkout.ProviderSessionAlreadyCompleted",
                "This Stripe Checkout Session has already been completed.");
        }

        var isExpired = string.Equals(session.Status, "expired", StringComparison.OrdinalIgnoreCase);
        return new HostedCheckoutResult(
            session.Id,
            session.Url ?? string.Empty,
            session.ExpiresAt,
            new ProviderCheckoutMetadata(),
            IsExpiredAtProvider: isExpired);
    }

    private Error MapStripeException(StripeException ex, Guid checkoutSessionId)
    {
        if (StripeMoneyConverter.IsAuthError(ex))
        {
            logger.LogWarning(ex, "Stripe authentication/authorization error for SessionId {SessionId}.", checkoutSessionId);
            return Error.Conflict("Checkout.ProviderAuthFailed", "Stripe authentication failed.");
        }

        if (StripeMoneyConverter.IsDefinitiveClientError(ex))
        {
            var codeSuffix = string.IsNullOrWhiteSpace(ex.StripeError?.Code)
                ? "Rejected"
                : ex.StripeError.Code;
            logger.LogWarning(ex, "Stripe definitive contract error ({Code}) for SessionId {SessionId}: {Message}",
                codeSuffix, checkoutSessionId, ex.Message);
            return Error.Validation($"Checkout.ProviderContract.{codeSuffix}", ex.Message);
        }

        logger.LogWarning(ex, "Transient Stripe API error for SessionId {SessionId} (Status {StatusCode}).",
            checkoutSessionId, ex.HttpStatusCode);
        return Error.Conflict("Checkout.ProviderTransient", "Stripe checkout request failed transiently.");
    }
}
