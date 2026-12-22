using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using ErrorOr;
using Microsoft.Extensions.Logging;
using Stripe;

namespace AlphaZero.Modules.Payments.Infrastructure.Providers.Stripe;

internal sealed class StripeRefundProvider(
    IPaymentSecretResolver secretResolver,
    IStripeClientFactory clientFactory,
    ILogger<StripeRefundProvider> logger) : IRefundProvider
{
    public string ProviderName => "stripe";

    public async Task<ErrorOr<ProviderRefundResult>> CreateRefundAsync(
        ProviderRefundRequest request,
        CancellationToken cancellationToken)
    {
        var minorAmount = StripeMoneyConverter.ToMinorUnits(request.Amount.Amount, request.Amount.Currency);
        if (minorAmount.IsError)
            return minorAmount.Errors;

        var apiKey = await secretResolver.ResolveAsync(
            request.CredentialSecretName,
            bypassCache: false,
            cancellationToken: cancellationToken);
        if (apiKey.IsError)
        {
            logger.LogWarning(
                "Unable to resolve Stripe API credential secret '{SecretName}' for RefundId {RefundId}: {Code} - {Description}",
                request.CredentialSecretName, request.RefundId, apiKey.FirstError.Code, apiKey.FirstError.Description);
            return Error.Conflict("Refund.ProviderAmbiguous", "Stripe API credential is unavailable.");
        }

        var client = clientFactory.Create(apiKey.Value);
        var refundService = new RefundService(client);

        var options = new RefundCreateOptions
        {
            Amount = minorAmount.Value,
            Reason = MapReason(request.ReasonCode),
            Metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["refund_id"] = request.RefundId.ToString("D"),
                ["purchase_id"] = request.PurchaseId.ToString("D"),
                ["tenant_id"] = request.TenantId.ToString("D")
            }
        };

        if (request.ExternalPaymentId.StartsWith("ch_", StringComparison.Ordinal))
            options.Charge = request.ExternalPaymentId;
        else
            options.PaymentIntent = request.ExternalPaymentId;

        var requestOptions = new RequestOptions
        {
            IdempotencyKey = request.RefundId.ToString("D")
        };

        try
        {
            var created = await refundService.CreateAsync(options, requestOptions, cancellationToken);
            if (string.IsNullOrWhiteSpace(created.Id))
            {
                return Error.Conflict("Refund.ProviderAmbiguous",
                    "Stripe refund response did not contain a refund identifier.");
            }

            logger.LogInformation(
                "Stripe refund call accepted for RefundId {RefundId}, PurchaseId {PurchaseId}: ExternalRefundId {ExternalRefundId}, Status {Status}.",
                request.RefundId, request.PurchaseId, created.Id, created.Status);

            return new ProviderRefundResult(created.Id);
        }
        catch (StripeException ex) when (StripeMoneyConverter.IsDefinitiveClientError(ex) && !StripeMoneyConverter.IsAuthError(ex))
        {
            var codeSuffix = string.IsNullOrWhiteSpace(ex.StripeError?.Code)
                ? "Rejected"
                : ex.StripeError.Code;
            logger.LogWarning(ex,
                "Stripe definitively rejected refund {RefundId} ({Code}): {Message}",
                request.RefundId, codeSuffix, ex.Message);
            return Error.Validation($"Refund.ProviderRejected.{codeSuffix}", "Stripe rejected the refund request.");
        }
        catch (StripeException ex)
        {
            logger.LogWarning(ex,
                "Stripe refund call ambiguous/transient for RefundId {RefundId} (Status {StatusCode}).",
                request.RefundId, ex.HttpStatusCode);
            return Error.Conflict("Refund.ProviderAmbiguous", "Stripe refund request failed transiently or had an ambiguous outcome.");
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(ex, "Stripe refund call timed out or failed transiently for RefundId {RefundId}.", request.RefundId);
            return Error.Conflict("Refund.ProviderAmbiguous", "Stripe refund request timed out or failed transiently.");
        }
    }

    private static string? MapReason(RefundReasonCode reasonCode) => reasonCode switch
    {
        RefundReasonCode.RequestedByCustomer => "requested_by_customer",
        RefundReasonCode.Duplicate => "duplicate",
        RefundReasonCode.Fraudulent => "fraudulent",
        _ => null
    };
}
