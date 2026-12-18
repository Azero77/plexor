using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Aftercare;

public sealed record RequestRefundResult(
    Guid RefundRequestId,
    Guid PurchaseId,
    string Status);

public sealed record RequestRefund(
    Guid TenantId,
    Guid UserId,
    Guid PurchaseId,
    string? Reason) : ICommand<RequestRefundResult>;

public sealed class RequestRefundHandler(
    IAftercareStore store,
    IProviderCapabilityRegistry capabilities) : IRequestHandler<RequestRefund, ErrorOr<RequestRefundResult>>
{
    public async Task<ErrorOr<RequestRefundResult>> Handle(
        RequestRefund request,
        CancellationToken cancellationToken)
    {
        var snapshot = await store.GetStudentPurchaseWithProviderAsync(
            request.TenantId, request.UserId, request.PurchaseId, cancellationToken);
        if (snapshot is null)
            return Error.NotFound("Purchase.NotFound", "Purchase was not found.");

        var providerName = ProviderName.Create(snapshot.ProviderName);
        if (providerName.IsError)
            return providerName.Errors;

        var refundProvider = capabilities.ResolveRefundProvider(providerName.Value);
        if (refundProvider.IsError)
        {
            return Error.Conflict(
                "RefundRequest.ProviderRefundUnsupported",
                $"Online refund requests are not supported for '{providerName.Value}' purchases. Please contact support to request a manual reversal review.");
        }

        return Error.Conflict(
            "RefundRequest.NotImplementedForProvider",
            $"Online refund requests for '{providerName.Value}' are not enabled in this release.");
    }
}
