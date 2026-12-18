using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Aftercare;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.IntegrationEvents;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MassTransit;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Finance;

public sealed record ReversePurchaseFromSupportResult(
    Guid CaseId,
    Guid RefundId,
    Guid PurchaseId,
    Guid OutgoingProviderTransactionId,
    Guid LedgerEntryId,
    string PurchaseStatus,
    bool AccessRevocationRequested,
    bool IsDuplicate);

public sealed record ReversePurchaseFromSupport(
    Guid CaseId,
    string ExternalTransactionId,
    DateTime OccurredAt,
    string EvidenceReference,
    Guid ActorUserId,
    string? Resolution = null) : ICommand<ReversePurchaseFromSupportResult>, ITransactionalCommand;

public sealed class ReversePurchaseFromSupportHandler(
    IFinanceReviewStore store,
    IAftercareStore aftercareStore,
    ILedgerWriter ledgerWriter,
    IPublishEndpoint publishEndpoint,
    IClock clock) : IRequestHandler<ReversePurchaseFromSupport, ErrorOr<ReversePurchaseFromSupportResult>>
{
    public async Task<ErrorOr<ReversePurchaseFromSupportResult>> Handle(
        ReversePurchaseFromSupport request,
        CancellationToken cancellationToken)
    {
        var reviewCase = await store.LockReviewCaseAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        if (reviewCase.Type != PaymentReviewCaseType.ProviderReversal)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only ProviderReversal review cases can be resolved with resolve-reversal.");

        var normalizedExternalTxId = request.ExternalTransactionId.Trim();

        if (reviewCase.Status == PaymentReviewCaseStatus.Resolved
            && reviewCase.ProviderTransactionId is { } existingTxId)
        {
            var existingTx = await store.GetMovementByIdAsync(existingTxId, cancellationToken);
            var existingRefund = await aftercareStore.GetRefundByReviewCaseAsync(reviewCase.Id, cancellationToken);
            var existingPurchase = reviewCase.PurchaseId is { } pid
                ? await store.GetPurchaseByIdAsync(pid, cancellationToken)
                : null;
            var existingEntryId = existingRefund is not null
                ? await aftercareStore.FindLedgerEntryIdByRefundAsync(existingRefund.Id, cancellationToken)
                : null;

            if (existingTx is not null
                && existingRefund is { Status: RefundStatus.Succeeded }
                && existingPurchase is not null
                && existingEntryId is { } entryId
                && string.Equals(existingTx.ExternalTransactionId, normalizedExternalTxId, StringComparison.Ordinal))
            {
                return new ReversePurchaseFromSupportResult(
                    reviewCase.Id,
                    existingRefund.Id,
                    existingPurchase.Id,
                    existingTx.Id,
                    entryId,
                    existingPurchase.Status.ToString(),
                    existingPurchase.Status == PurchaseStatus.Refunded || existingRefund.RevokeAccess,
                    IsDuplicate: true);
            }

            return Error.Conflict("PaymentReviewCase.AlreadyResolved",
                "Payment Review Case is already resolved with a different outgoing movement.");
        }

        if (reviewCase.Status != PaymentReviewCaseStatus.Approved)
            return Error.Conflict("PaymentReviewCase.NotApproved",
                $"Payment Review Case must be Approved before resolution (current status: '{reviewCase.Status}').");

        if (reviewCase.PurchaseId is not { } purchaseId || reviewCase.TenantId is null)
            return Error.Conflict("PaymentReviewCase.PurchaseMissing",
                "ProviderReversal review case is missing Purchase or Tenant identity.");

        await store.LockMovementIdentityAsync(reviewCase.ProviderAccountId, normalizedExternalTxId, cancellationToken);
        var existingMovement = await store.FindMovementByExternalIdAsync(
            reviewCase.ProviderAccountId, normalizedExternalTxId, cancellationToken);

        var now = clock.Now;
        ProviderTransaction outgoingMovement;

        if (existingMovement is not null)
        {
            if (existingMovement.Direction != ProviderTransactionDirection.Outgoing
                || existingMovement.Type is not (ProviderTransactionType.Refund or ProviderTransactionType.Transfer))
            {
                return Error.Conflict("ProviderReversal.OutgoingMovementTypeMismatch",
                    "Existing Provider Transaction does not represent an outgoing refund or transfer.");
            }

            if (existingMovement.Amount != reviewCase.Amount)
            {
                return Error.Conflict("ProviderReversal.OutgoingMovementAmountMismatch",
                    "Existing outgoing Provider Transaction amount/currency does not match the approved reversal amount.");
            }

            if (await store.IsOutgoingMovementLinkedAsync(existingMovement.Id, cancellationToken))
            {
                return Error.Conflict("ProviderReversal.OutgoingMovementAlreadyLinked",
                    "This outgoing Provider Transaction is already linked to another case, refund, or settlement.");
            }

            outgoingMovement = existingMovement;
        }
        else
        {
            var zeroFee = Money.Create(0m, reviewCase.Amount.Currency, allowZero: true);
            if (zeroFee.IsError) return zeroFee.Errors;

            var occurredAtUtc = PaymentTimestamps.NormalizeUtc(request.OccurredAt);
            var recorded = ProviderTransaction.Record(
                Guid.CreateVersion7(),
                reviewCase.ProviderAccountId,
                null,
                normalizedExternalTxId,
                null,
                null,
                ProviderTransactionType.Refund,
                ProviderTransactionDirection.Outgoing,
                reviewCase.Amount,
                zeroFee.Value,
                occurredAtUtc,
                now);
            if (recorded.IsError) return recorded.Errors;

            outgoingMovement = recorded.Value;
            await store.AddMovementAsync(outgoingMovement, cancellationToken);
            // Flush movement before ExecuteUpdateAsync sets Refund/ReviewCase FKs to ProviderTransactions.
            await store.FlushPendingRowsAsync(cancellationToken);
        }

        // Global lock order: PaymentReviewCase (locked) -> Refund -> Purchase -> AcademyPayable
        var refund = await aftercareStore.LockRefundByReviewCaseAsync(reviewCase.Id, cancellationToken);
        if (refund is null)
            return Error.Conflict("ProviderReversal.RefundReservationMissing",
                "Approved ProviderReversal review case has no reserved Pending Refund.");

        var purchase = await aftercareStore.LockPurchaseAsync(purchaseId, cancellationToken);
        if (purchase is null)
            return Error.NotFound("Purchase.NotFound", "Target Purchase was not found.");

        await store.EnsureAcademyPayableAccountAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, now, cancellationToken);
        await aftercareStore.LockAcademyPayableAccountAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, cancellationToken);

        var succeedRefund = refund.Succeed(outgoingMovement.Id, now);
        if (succeedRefund.IsError) return succeedRefund.Errors;

        var refundability = await aftercareStore.GetRefundabilitySnapshotAsync(
            purchase.Id, excludeRefundId: refund.Id, cancellationToken);
        var confirmedReversalTotal = refundability.SucceededRefundsExcludingCurrent
            + refundability.WithdrawnUnreinstatedDisputeExposure
            + refund.Amount.Amount;

        var purchaseTransition = purchase.RecordConfirmedRefund(
            refund.Amount, confirmedReversalTotal, outgoingMovement.OccurredAt);
        if (purchaseTransition.IsError) return purchaseTransition.Errors;

        var resolutionText = string.IsNullOrWhiteSpace(request.Resolution)
            ? $"Reversed {refund.Amount.Amount} {refund.Amount.Currency} via {normalizedExternalTxId} (evidence: {request.EvidenceReference.Trim()})"
            : request.Resolution.Trim();

        var resolved = reviewCase.ResolveProviderReversal(outgoingMovement.Id, resolutionText, now);
        if (resolved.IsError) return resolved.Errors;

        await aftercareStore.UpdateRefundAsync(refund, cancellationToken);
        await aftercareStore.UpdatePurchaseAsync(purchase, cancellationToken);
        await store.UpdateReviewCaseAsync(reviewCase, cancellationToken);
        // SQL post_ledger_entry validates outgoing ProviderTransaction, Succeeded Refund, and updated Purchase.
        await store.FlushPendingRowsAsync(cancellationToken);

        var accounts = await aftercareStore.GetReversalAccountsAsync(
            purchase.TenantId, purchase.ProviderAccountId, purchase.SettlementAmount.Currency, cancellationToken);
        if (!accounts.ContainsKey(LedgerAccountRole.ProviderAsset)
            || !accounts.ContainsKey(LedgerAccountRole.AcademyPayable)
            || !accounts.ContainsKey(LedgerAccountRole.PlatformRevenue)
            || !accounts.ContainsKey(LedgerAccountRole.ProviderFees))
        {
            return Error.Conflict("ProviderReversal.StructuralAccountsMissing",
                "Required Ledger accounts for RefundReversal are not provisioned.");
        }

        var posting = LedgerPostingFactory.RefundReversal(
            Guid.CreateVersion7(),
            purchase.TenantId,
            purchase.ProviderAccountId,
            outgoingMovement.Id,
            purchase.Id,
            refund.Id,
            refund.Amount,
            refund.ProviderFeeRefunded,
            purchase.CommissionShare,
            accounts[LedgerAccountRole.ProviderAsset],
            accounts[LedgerAccountRole.AcademyPayable],
            accounts[LedgerAccountRole.PlatformRevenue],
            accounts[LedgerAccountRole.ProviderFees],
            outgoingMovement.OccurredAt,
            resolutionText);
        if (posting.IsError) return posting.Errors;

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);

        var shouldRevokeAccess = purchase.Status == PurchaseStatus.Refunded || refund.RevokeAccess;
        var auditId = await store.AddAuditAsync(
            purchase.TenantId,
            refund.Id,
            "PurchaseReversedFromSupport",
            JsonSerializer.Serialize(new
            {
                caseId = reviewCase.Id,
                refundId = refund.Id,
                purchaseId = purchase.Id,
                outgoingProviderTransactionId = outgoingMovement.Id,
                externalTransactionId = outgoingMovement.ExternalTransactionId,
                evidenceReference = request.EvidenceReference.Trim(),
                ledgerEntryId,
                reversedAmount = refund.Amount.Amount,
                currency = refund.Amount.Currency,
                purchaseStatus = purchase.Status.ToString(),
                revokeAccess = shouldRevokeAccess,
                actorUserId = request.ActorUserId
            }),
            now,
            cancellationToken);

        if (shouldRevokeAccess)
        {
            var product = await store.GetProductAsync(purchase.ProductId, cancellationToken);
            if (product is null)
                return Error.NotFound("Product.NotFound", "Target Product mirror was not found.");

            await publishEndpoint.Publish(
                new PurchaseAccessRevocationRequestedIntegrationEvent(
                    Guid.NewGuid(),
                    purchase.TenantId,
                    purchase.Id,
                    purchase.UserId,
                    product.TargetResourceArn,
                    "Refund",
                    refund.Id,
                    auditId),
                cancellationToken);
        }

        return new ReversePurchaseFromSupportResult(
            reviewCase.Id,
            refund.Id,
            purchase.Id,
            outgoingMovement.Id,
            ledgerEntryId,
            purchase.Status.ToString(),
            shouldRevokeAccess,
            IsDuplicate: false);
    }
}
