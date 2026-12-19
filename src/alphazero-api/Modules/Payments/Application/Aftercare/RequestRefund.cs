using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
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
    string? Reason) : ICommand<RequestRefundResult>, ITransactionalCommand;

public sealed class RequestRefundHandler(
    IAftercareStore store,
    IProviderCapabilityRegistry capabilities,
    IClock clock) : IRequestHandler<RequestRefund, ErrorOr<RequestRefundResult>>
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

        var purchase = await store.LockPurchaseAsync(request.PurchaseId, cancellationToken);
        if (purchase is null || purchase.TenantId != request.TenantId || purchase.UserId != request.UserId)
            return Error.NotFound("Purchase.NotFound", "Purchase was not found.");

        var windowDays = await store.GetAcademyRefundWindowDaysAsync(request.TenantId, cancellationToken);
        if (windowDays is null or <= 0)
        {
            return Error.Conflict(
                "RefundRequest.SelfServiceDisabled",
                "Self-service refund requests are disabled for this Academy.");
        }

        var now = PaymentTimestamps.NormalizeUtc(clock.Now);
        var windowExpiresAt = PaymentTimestamps.NormalizeUtc(purchase.PaidAt).AddDays(windowDays.Value);
        if (now > windowExpiresAt)
        {
            return Error.Conflict(
                "RefundRequest.WindowExpired",
                $"The {windowDays.Value}-day self-service refund window for this Purchase has expired.");
        }

        if (await store.HasOpenDisputeAsync(purchase.Id, cancellationToken))
        {
            return Error.Conflict(
                "RefundRequest.OpenDisputeExists",
                "Cannot submit a refund request while a dispute is open on this Purchase.");
        }

        if (await store.HasOpenRefundRequestAsync(purchase.Id, cancellationToken))
        {
            return Error.Conflict(
                "RefundRequest.AlreadyOpen",
                "An open refund request already exists for this Purchase.");
        }

        if (await store.HasPendingRefundAsync(purchase.Id, cancellationToken))
        {
            return Error.Conflict(
                "RefundRequest.PendingRefundExists",
                "A refund is already in progress for this Purchase.");
        }

        var refundability = await store.GetRefundabilitySnapshotAsync(purchase.Id, excludeRefundId: null, cancellationToken);
        var pendingAndSucceeded = Money.Create(
            refundability.PendingAndSucceededRefunds, purchase.SettlementAmount.Currency, allowZero: true);
        if (pendingAndSucceeded.IsError) return pendingAndSucceeded.Errors;

        var disputeExposure = Money.Create(
            refundability.WithdrawnUnreinstatedDisputeExposure, purchase.SettlementAmount.Currency, allowZero: true);
        if (disputeExposure.IsError) return disputeExposure.Errors;

        var rawRemaining = RefundabilityPolicy.ComputeRawRemainingAmount(
            purchase.SettlementAmount, pendingAndSucceeded.Value, disputeExposure.Value);
        if (rawRemaining.IsError) return rawRemaining.Errors;

        if (rawRemaining.Value <= 0m)
        {
            return Error.Conflict(
                "RefundRequest.NoRemainingCapacity",
                "This Purchase has no remaining refundable balance.");
        }

        var created = RefundRequest.Create(
            Guid.CreateVersion7(),
            purchase.Id,
            purchase.TenantId,
            request.UserId,
            request.Reason,
            purchase.SettlementAmount.Currency,
            now);
        if (created.IsError) return created.Errors;

        await store.AddRefundRequestAsync(created.Value, cancellationToken);
        await store.FlushPendingRowsAsync(cancellationToken);

        await store.AddAuditAsync(
            purchase.TenantId,
            created.Value.Id,
            "RefundRequestCreated",
            JsonSerializer.Serialize(new
            {
                refundRequestId = created.Value.Id,
                purchaseId = purchase.Id,
                requestedByUserId = request.UserId,
                currency = created.Value.Currency,
                remainingRefundable = rawRemaining.Value
            }),
            now,
            cancellationToken);

        return new RequestRefundResult(created.Value.Id, purchase.Id, created.Value.Status.ToString());
    }
}
