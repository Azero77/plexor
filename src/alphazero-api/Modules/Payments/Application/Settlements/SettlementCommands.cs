using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Settlements;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Settlements;

public sealed record SettlementDto(
    Guid Id,
    Guid TenantId,
    Guid ProviderAccountId,
    Guid PaymentReviewCaseId,
    Guid PayableAccountId,
    Guid SourceAccountId,
    Guid? ProviderTransactionId,
    decimal Amount,
    string Currency,
    Guid RecordedByUserId,
    Guid ApprovedByUserId,
    DateTime RecordedAt,
    string ExternalReference,
    string DestinationSnapshot,
    string EvidenceReference,
    string? Notes,
    Guid? LedgerEntryId,
    Guid? StaleSettlementFindingId,
    bool IsStaleSettlement);

public sealed record SettlementRevalidationDto(
    Guid CaseId,
    bool IsValid,
    string? BlockedReason,
    decimal RequestedAmount,
    SettlementPositionResult? Position);

public sealed record OpenSettlementReview(
    Guid TenantId,
    Guid ProviderAccountId,
    Guid PayableAccountId,
    Guid SourceAccountId,
    string DestinationSnapshot,
    decimal Amount,
    string Currency,
    Guid OpenedByUserId,
    string? ProviderSupportReference,
    string EvidenceReference) : ICommand<PaymentReviewCaseDto>, ITransactionalCommand;

public sealed record RevalidateSettlementIntent(
    Guid CaseId) : ICommand<SettlementRevalidationDto>, ITransactionalCommand;

public sealed record RecordSettlement(
    Guid CaseId,
    Guid RecordedByUserId,
    Guid? ProviderTransactionId,
    string ExternalReference,
    string EvidenceReference,
    string? Notes = null) : ICommand<SettlementDto>, ITransactionalCommand;

public static class SettlementPolicyEvaluator
{
    public static ErrorOr<SettlementPositionResult> EvaluateFromSnapshot(
        SettlementPolicyDataSnapshot snapshot,
        SettlementOptions options,
        DateTime utcNow) =>
        SettlementPolicy.Evaluate(new SettlementPolicyInput(
            snapshot.Currency,
            utcNow,
            snapshot.LedgerBalance,
            snapshot.PendingRefundsPayable,
            snapshot.RequiresDailyReconciliation,
            snapshot.ProviderAccountStatus,
            snapshot.HasUnresolvedCriticalBalanceDrift,
            snapshot.LastDailyReconciliationSyncedUntilUtc,
            options.GetStalenessThreshold(),
            snapshot.RouteRisk,
            snapshot.OverrideRisk,
            snapshot.Captures));
}

public sealed class OpenSettlementReviewHandler(
    ISettlementStore settlementStore,
    IFinanceReviewStore reviewStore,
    IClock clock) : IRequestHandler<OpenSettlementReview, ErrorOr<PaymentReviewCaseDto>>
{
    public async Task<ErrorOr<PaymentReviewCaseDto>> Handle(
        OpenSettlementReview request,
        CancellationToken cancellationToken)
    {
        var amountResult = Money.Create(request.Amount, request.Currency);
        if (amountResult.IsError) return amountResult.Errors;
        var amount = amountResult.Value;

        if (!IsValidJsonObject(request.DestinationSnapshot))
        {
            return Error.Validation(
                "Settlement.DestinationSnapshot",
                "DestinationSnapshot must be a valid JSON object.");
        }

        var providerAccount = await settlementStore.GetProviderAccountAsync(request.ProviderAccountId, cancellationToken);
        if (providerAccount is null)
            return Error.NotFound("ProviderAccount.NotFound", "Provider Account was not found.");

        var payableAccount = await settlementStore.LockPayableAccountAsync(request.PayableAccountId, cancellationToken);
        if (payableAccount is null)
            return Error.NotFound("Settlement.PayableAccountNotFound", "AcademyPayable Ledger account was not found.");

        if (payableAccount.Role != LedgerAccountRole.AcademyPayable
            || payableAccount.TenantId != request.TenantId
            || payableAccount.ProviderAccountId != request.ProviderAccountId
            || !string.Equals(payableAccount.Currency, amount.Currency, StringComparison.Ordinal))
        {
            return Error.Conflict(
                "Settlement.InvalidPayableAccount",
                "Payable account must be an AcademyPayable account matching Tenant, ProviderAccount, and Currency.");
        }

        var sourceAccount = await settlementStore.GetLedgerAccountAsync(request.SourceAccountId, cancellationToken);
        if (sourceAccount is null)
            return Error.NotFound("Settlement.SourceAccountNotFound", "Source Ledger account was not found.");

        var validSource =
            string.Equals(sourceAccount.Currency, amount.Currency, StringComparison.Ordinal)
            && sourceAccount.TenantId is null
            && ((sourceAccount.Role == LedgerAccountRole.ProviderAsset && sourceAccount.ProviderAccountId == request.ProviderAccountId)
                || (sourceAccount.Role is LedgerAccountRole.Bank or LedgerAccountRole.Cash && sourceAccount.ProviderAccountId is null));

        if (!validSource)
        {
            return Error.Conflict(
                "Settlement.InvalidSourceAccount",
                "Source account must be a same-currency ProviderAsset for this ProviderAccount or a provider-neutral Bank/Cash account.");
        }

        if (await settlementStore.HasInFlightSettlementCaseAsync(payableAccount.Id, cancellationToken))
        {
            return Error.Conflict(
                "Settlement.InFlightCaseExists",
                "An open or approved Settlement review case already exists for this AcademyPayable account.");
        }

        var now = clock.Now;
        var caseId = Guid.CreateVersion7();
        var created = PaymentReviewCase.OpenSettlement(
            caseId,
            request.TenantId,
            request.ProviderAccountId,
            payableAccount.Id,
            sourceAccount.Id,
            request.DestinationSnapshot,
            amount,
            request.OpenedByUserId,
            request.ProviderSupportReference,
            request.EvidenceReference,
            now);

        if (created.IsError) return created.Errors;

        await reviewStore.AddReviewCaseAsync(created.Value, cancellationToken);
        await settlementStore.AddAuditAsync(
            created.Value.TenantId,
            created.Value.Id,
            "SettlementReviewOpened",
            JsonSerializer.Serialize(new
            {
                caseId = created.Value.Id,
                payableAccountId = created.Value.PayableAccountId,
                sourceAccountId = created.Value.SourceAccountId,
                amount = created.Value.Amount.Amount,
                currency = created.Value.Amount.Currency,
                openedByUserId = created.Value.OpenedByUserId,
                evidenceReference = created.Value.EvidenceReference
            }),
            now,
            cancellationToken);

        return new PaymentReviewCaseDto(
            created.Value.Id,
            created.Value.TenantId,
            created.Value.ProviderAccountId,
            created.Value.PayableAccountId,
            created.Value.CheckoutSessionId,
            created.Value.TargetUserId,
            created.Value.TargetProductId,
            created.Value.TargetPriceId,
            created.Value.TargetProviderCurrencyRouteId,
            created.Value.PurchaseId,
            created.Value.ProviderTransactionId,
            created.Value.ResolutionProviderTransactionId,
            created.Value.Amount.Amount,
            created.Value.Amount.Currency,
            created.Value.Type.ToString(),
            created.Value.Status.ToString(),
            created.Value.OpenedByUserId,
            created.Value.ApprovedByUserId,
            created.Value.ProviderSupportReference,
            created.Value.EvidenceReference,
            created.Value.Resolution,
            created.Value.CreatedAt,
            created.Value.ResolvedAt);
    }

    private static bool IsValidJsonObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public sealed class RevalidateSettlementIntentHandler(
    IFinanceReviewStore reviewStore,
    ISettlementStore settlementStore,
    SettlementOptions options,
    IClock clock) : IRequestHandler<RevalidateSettlementIntent, ErrorOr<SettlementRevalidationDto>>
{
    public async Task<ErrorOr<SettlementRevalidationDto>> Handle(
        RevalidateSettlementIntent request,
        CancellationToken cancellationToken)
    {
        var reviewCase = await reviewStore.GetReviewCaseAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        if (reviewCase.Type != PaymentReviewCaseType.Settlement)
        {
            return Error.Conflict(
                "PaymentReviewCase.InvalidType",
                "Only Settlement review cases can be revalidated.");
        }

        if (reviewCase.Status != PaymentReviewCaseStatus.Approved)
        {
            return new SettlementRevalidationDto(
                reviewCase.Id,
                IsValid: false,
                BlockedReason: $"CaseStatus:{reviewCase.Status}",
                reviewCase.Amount.Amount,
                Position: null);
        }

        if (reviewCase.TenantId is null || reviewCase.PayableAccountId is null || reviewCase.SourceAccountId is null)
        {
            return new SettlementRevalidationDto(
                reviewCase.Id,
                IsValid: false,
                BlockedReason: "MissingSettlementAccounts",
                reviewCase.Amount.Amount,
                Position: null);
        }

        var payableAccount = await settlementStore.LockPayableAccountAsync(reviewCase.PayableAccountId.Value, cancellationToken);
        if (payableAccount is null
            || payableAccount.Role != LedgerAccountRole.AcademyPayable
            || payableAccount.TenantId != reviewCase.TenantId
            || payableAccount.ProviderAccountId != reviewCase.ProviderAccountId
            || !string.Equals(payableAccount.Currency, reviewCase.Amount.Currency, StringComparison.Ordinal))
        {
            return new SettlementRevalidationDto(
                reviewCase.Id,
                IsValid: false,
                BlockedReason: "PayableAccountMismatch",
                reviewCase.Amount.Amount,
                Position: null);
        }

        var snapshot = await settlementStore.GetSettlementPolicyDataAsync(
            reviewCase.TenantId.Value,
            reviewCase.ProviderAccountId,
            payableAccount.Id,
            reviewCase.Amount.Currency,
            cancellationToken);

        if (snapshot is null)
        {
            return new SettlementRevalidationDto(
                reviewCase.Id,
                IsValid: false,
                BlockedReason: "RoutePolicyMissing",
                reviewCase.Amount.Amount,
                Position: null);
        }

        var evaluation = SettlementPolicyEvaluator.EvaluateFromSnapshot(snapshot, options, clock.Now);
        if (evaluation.IsError)
        {
            return new SettlementRevalidationDto(
                reviewCase.Id,
                IsValid: false,
                BlockedReason: evaluation.FirstError.Code,
                reviewCase.Amount.Amount,
                Position: null);
        }

        var position = evaluation.Value;
        if (position.IsAccountBlocked)
        {
            return new SettlementRevalidationDto(
                reviewCase.Id,
                IsValid: false,
                BlockedReason: position.AccountBlockReason,
                reviewCase.Amount.Amount,
                position);
        }

        if (reviewCase.Amount.Amount > position.SettleableBalance)
        {
            return new SettlementRevalidationDto(
                reviewCase.Id,
                IsValid: false,
                BlockedReason: "InsufficientSettleableBalance",
                reviewCase.Amount.Amount,
                position);
        }

        return new SettlementRevalidationDto(
            reviewCase.Id,
            IsValid: true,
            BlockedReason: null,
            reviewCase.Amount.Amount,
            position);
    }
}

public sealed class RecordSettlementHandler(
    IFinanceReviewStore reviewStore,
    ISettlementStore settlementStore,
    ILedgerWriter ledgerWriter,
    SettlementOptions options,
    IClock clock) : IRequestHandler<RecordSettlement, ErrorOr<SettlementDto>>
{
    public async Task<ErrorOr<SettlementDto>> Handle(
        RecordSettlement request,
        CancellationToken cancellationToken)
    {
        var reviewCase = await reviewStore.LockReviewCaseAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        if (reviewCase.Type != PaymentReviewCaseType.Settlement)
        {
            return Error.Conflict(
                "PaymentReviewCase.InvalidType",
                "Only Settlement review cases can be recorded as settlements.");
        }

        if (reviewCase.Status == PaymentReviewCaseStatus.Resolved)
        {
            var existing = await settlementStore.GetSettlementByReviewCaseAsync(reviewCase.Id, cancellationToken);
            if (existing is not null)
            {
                return Error.Conflict(
                    "Settlement.AlreadyRecorded",
                    "A Settlement has already been recorded for this review case.");
            }
        }

        if (reviewCase.Status != PaymentReviewCaseStatus.Approved)
        {
            return Error.Conflict(
                "PaymentReviewCase.NotApproved",
                $"Settlement review case must be Approved before recording (current status: '{reviewCase.Status}').");
        }

        if (reviewCase.ApprovedByUserId is null || reviewCase.TenantId is null
            || reviewCase.PayableAccountId is null || reviewCase.SourceAccountId is null
            || string.IsNullOrWhiteSpace(reviewCase.DestinationSnapshot))
        {
            return Error.Conflict(
                "Settlement.InvalidReviewIntent",
                "Settlement review case is missing required approved intent fields.");
        }

        if (request.RecordedByUserId == reviewCase.ApprovedByUserId.Value)
        {
            return Error.Forbidden(
                "Settlement.MakerCheckerViolation",
                "RecordedByUserId must differ from ApprovedByUserId.");
        }

        if (request.RecordedByUserId != reviewCase.OpenedByUserId)
        {
            return Error.Forbidden(
                "Settlement.RecorderMustBeMaker",
                "RecordedByUserId must match the Settlement case maker (OpenedByUserId).");
        }

        var sourceAccount = await settlementStore.GetLedgerAccountAsync(reviewCase.SourceAccountId.Value, cancellationToken);
        if (sourceAccount is null)
            return Error.NotFound("Settlement.SourceAccountNotFound", "Source Ledger account was not found.");

        // Validate source account proof rules and acquire locks in strict global order:
        // ProviderTransactions -> AcademyPayable -> post_ledger_entry.
        if (sourceAccount.Role == LedgerAccountRole.ProviderAsset)
        {
            if (request.ProviderTransactionId is null || request.ProviderTransactionId == Guid.Empty)
            {
                return Error.Validation(
                    "Settlement.ProviderTransactionRequired",
                    "ProviderAsset settlements require a confirmed outgoing ProviderTransactionId.");
            }

            var movement = await settlementStore.LockOutgoingMovementAsync(request.ProviderTransactionId.Value, cancellationToken);
            if (movement is null)
            {
                return Error.NotFound(
                    "Settlement.ProviderTransactionNotFound",
                    "Outgoing Provider Transaction was not found.");
            }

            if (movement.ProviderAccountId != reviewCase.ProviderAccountId
                || movement.Direction != ProviderTransactionDirection.Outgoing
                || !string.Equals(movement.Amount.Currency, reviewCase.Amount.Currency, StringComparison.Ordinal)
                || movement.Amount.Amount != reviewCase.Amount.Amount)
            {
                return Error.Conflict(
                    "Settlement.ProviderTransactionMismatch",
                    "Outgoing Provider Transaction must match Settlement ProviderAccount, Currency, and Amount.");
            }

            if (await settlementStore.IsMovementLinkedToSettlementAsync(movement.Id, cancellationToken))
            {
                return Error.Conflict(
                    "Settlement.ProviderTransactionAlreadyLinked",
                    "Outgoing Provider Transaction is already linked to another Settlement.");
            }
        }
        else if (sourceAccount.Role is LedgerAccountRole.Bank or LedgerAccountRole.Cash)
        {
            if (request.ProviderTransactionId.HasValue)
            {
                return Error.Validation(
                    "Settlement.ProviderTransactionForbidden",
                    "Bank and Cash settlements must not specify a ProviderTransactionId.");
            }
        }
        else
        {
            return Error.Conflict(
                "Settlement.InvalidSourceAccount",
                $"Source account role '{sourceAccount.Role}' is not valid for a Settlement.");
        }

        var payableAccount = await settlementStore.LockPayableAccountAsync(reviewCase.PayableAccountId.Value, cancellationToken);
        if (payableAccount is null)
            return Error.NotFound("Settlement.PayableAccountNotFound", "AcademyPayable Ledger account was not found.");

        var now = clock.Now;

        // Recompute SettleableBalance under payable lock to detect post-approval drift.
        // Confirmed cash that already left MUST still be booked once (allowing negative payable)
        // with a Critical StaleSettlement reconciliation finding.
        var snapshot = await settlementStore.GetSettlementPolicyDataAsync(
            reviewCase.TenantId.Value,
            reviewCase.ProviderAccountId,
            payableAccount.Id,
            reviewCase.Amount.Currency,
            cancellationToken);

        string? staleReason = null;
        decimal observedSettleable = 0m;
        if (snapshot is null)
        {
            staleReason = "RoutePolicyMissing";
        }
        else
        {
            var evaluation = SettlementPolicyEvaluator.EvaluateFromSnapshot(snapshot, options, now);
            if (evaluation.IsError)
            {
                staleReason = evaluation.FirstError.Code;
            }
            else
            {
                observedSettleable = evaluation.Value.SettleableBalance;
                if (evaluation.Value.IsAccountBlocked)
                    staleReason = evaluation.Value.AccountBlockReason;
                else if (reviewCase.Amount.Amount > evaluation.Value.SettleableBalance)
                    staleReason = "InsufficientSettleableBalance";
            }
        }

        var settlementId = Guid.CreateVersion7();
        var settlementResult = Settlement.Create(
            settlementId,
            reviewCase.TenantId.Value,
            reviewCase.ProviderAccountId,
            reviewCase.Id,
            payableAccount.Id,
            sourceAccount.Id,
            sourceAccount.Role,
            request.ProviderTransactionId,
            reviewCase.Amount,
            request.RecordedByUserId,
            reviewCase.ApprovedByUserId.Value,
            now,
            request.ExternalReference,
            reviewCase.DestinationSnapshot,
            request.EvidenceReference,
            request.Notes);

        if (settlementResult.IsError) return settlementResult.Errors;
        var settlement = settlementResult.Value;

        var resolutionText = staleReason is null
            ? $"Settled {settlement.Amount.Amount} {settlement.Amount.Currency} (ref: {settlement.ExternalReference})"
            : $"Settled stale {settlement.Amount.Amount} {settlement.Amount.Currency} (ref: {settlement.ExternalReference}; reason: {staleReason})";

        var resolved = reviewCase.ResolveSettlement(request.ProviderTransactionId, resolutionText, now);
        if (resolved.IsError) return resolved.Errors;

        // Flush order required by SQL triggers:
        // 1. PaymentReviewCase (Approved -> Resolved) before Settlement insert (TR_Settlements_References)
        // 2. Settlement insert before post_ledger_entry (TR_LedgerEntries_References)
        await reviewStore.UpdateReviewCaseAsync(reviewCase, cancellationToken);
        await settlementStore.FlushPendingRowsAsync(cancellationToken);

        await settlementStore.AddSettlementAsync(settlement, cancellationToken);
        await settlementStore.FlushPendingRowsAsync(cancellationToken);

        var posting = LedgerPostingFactory.Settlement(
            Guid.CreateVersion7(),
            settlement.TenantId,
            settlement.ProviderAccountId,
            settlement.Id,
            reviewCase.Id,
            settlement.Amount,
            payableAccount.Id,
            sourceAccount.Id,
            sourceAccount.Role,
            resolutionText);

        if (posting.IsError) return posting.Errors;
        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);

        Guid? staleFindingId = null;
        if (staleReason is not null)
        {
            AlphaZero.Modules.Payments.Application.Observability.PaymentsTelemetry
                .RecordCriticalFinding("StaleSettlement");
            staleFindingId = await settlementStore.AddStaleSettlementFindingAsync(
                settlement.ProviderAccountId,
                settlement.Id,
                reviewCase.Id,
                payableAccount.Id,
                settlement.Amount.Amount,
                observedSettleable,
                settlement.Amount.Currency,
                staleReason,
                now,
                cancellationToken);
        }

        await settlementStore.AddAuditAsync(
            settlement.TenantId,
            settlement.Id,
            "SettlementRecorded",
            JsonSerializer.Serialize(new
            {
                settlementId = settlement.Id,
                caseId = reviewCase.Id,
                payableAccountId = settlement.PayableAccountId,
                sourceAccountId = settlement.SourceAccountId,
                providerTransactionId = settlement.ProviderTransactionId,
                amount = settlement.Amount.Amount,
                currency = settlement.Amount.Currency,
                externalReference = settlement.ExternalReference,
                recordedByUserId = settlement.RecordedByUserId,
                approvedByUserId = settlement.ApprovedByUserId,
                ledgerEntryId,
                isStaleSettlement = staleReason is not null,
                staleReason,
                staleFindingId
            }),
            now,
            cancellationToken);

        return new SettlementDto(
            settlement.Id,
            settlement.TenantId,
            settlement.ProviderAccountId,
            settlement.PaymentReviewCaseId,
            settlement.PayableAccountId,
            settlement.SourceAccountId,
            settlement.ProviderTransactionId,
            settlement.Amount.Amount,
            settlement.Amount.Currency,
            settlement.RecordedByUserId,
            settlement.ApprovedByUserId,
            settlement.RecordedAt,
            settlement.ExternalReference,
            settlement.DestinationSnapshot,
            settlement.EvidenceReference,
            settlement.Notes,
            ledgerEntryId,
            staleFindingId,
            staleReason is not null);
    }
}
