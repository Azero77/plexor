using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Ledger;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Finance;

public sealed record ManualAdjustmentLineInput(
    Guid AccountId,
    string Direction,
    decimal Amount,
    string Currency);

public sealed record ManualAdjustmentLineDto(
    Guid AccountId,
    string Direction,
    decimal Amount,
    string Currency);

public sealed record ResolveManualCorrectionResult(
    Guid CaseId,
    Guid LedgerEntryId,
    bool IsDuplicate);

public sealed record ResolveManualCorrection(
    Guid CaseId,
    Guid ActorUserId,
    string? Resolution = null) : ICommand<ResolveManualCorrectionResult>, ITransactionalCommand;

public static class ManualCorrectionAccountPolicy
{
    public static ErrorOr<IReadOnlyList<LedgerLine>> ValidateAndBuildLedgerLines(
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        IReadOnlyList<ManualAdjustmentLine> lines,
        IReadOnlyDictionary<Guid, LedgerAccountSummary> accounts)
    {
        var ledgerLines = new List<LedgerLine>(lines.Count);

        foreach (var line in lines)
        {
            if (!accounts.TryGetValue(line.AccountId, out var account))
            {
                return Error.NotFound("ManualCorrection.AccountNotFound",
                    $"Ledger account '{line.AccountId}' was not found.");
            }

            if (!account.IsActive)
            {
                return Error.Conflict("ManualCorrection.AccountInactive",
                    $"Ledger account '{line.AccountId}' is not active.");
            }

            if (account.Role is LedgerAccountRole.Bank or LedgerAccountRole.Cash)
            {
                return Error.Validation("ManualCorrection.ForbiddenAccountRole",
                    $"ManualCorrection cannot target provider-neutral '{account.Role}' accounts.");
            }

            if (account.ProviderAccountId is null || account.ProviderAccountId != providerAccountId)
            {
                return Error.Validation("ManualCorrection.ProviderAccountMismatch",
                    $"Ledger account '{line.AccountId}' does not belong to ProviderAccount '{providerAccountId}'.");
            }

            if (!string.Equals(account.Currency, currency, StringComparison.Ordinal))
            {
                return Error.Validation("ManualCorrection.CurrencyMismatch",
                    $"Ledger account '{line.AccountId}' currency '{account.Currency}' does not match '{currency}'.");
            }

            if (account.TenantId is not null && account.TenantId != tenantId)
            {
                return Error.Validation("ManualCorrection.TenantMismatch",
                    $"Ledger account '{line.AccountId}' belongs to a different tenant.");
            }

            var createdLine = LedgerLine.Create(
                Guid.CreateVersion7(),
                account.Id,
                account.Role,
                line.Direction,
                line.Amount,
                tenantId);
            if (createdLine.IsError) return createdLine.Errors;

            ledgerLines.Add(createdLine.Value);
        }

        return ledgerLines;
    }
}

public sealed class ResolveManualCorrectionHandler(
    IFinanceReviewStore store,
    ILedgerWriter ledgerWriter,
    IClock clock) : IRequestHandler<ResolveManualCorrection, ErrorOr<ResolveManualCorrectionResult>>
{
    public async Task<ErrorOr<ResolveManualCorrectionResult>> Handle(
        ResolveManualCorrection request,
        CancellationToken cancellationToken)
    {
        var reviewCase = await store.LockReviewCaseAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        if (reviewCase.Type != PaymentReviewCaseType.ManualCorrection)
            return Error.Conflict("PaymentReviewCase.InvalidType",
                "Only ManualCorrection review cases can be resolved with resolve-adjustment.");

        if (reviewCase.Status == PaymentReviewCaseStatus.Resolved)
        {
            var existingEntryId = await store.FindLedgerEntryIdByReviewCaseAsync(reviewCase.Id, cancellationToken);
            if (existingEntryId is { } entryId)
                return new ResolveManualCorrectionResult(reviewCase.Id, entryId, IsDuplicate: true);

            return Error.Conflict("PaymentReviewCase.ResolvedWithoutLedgerEntry",
                "Resolved ManualCorrection case has no matching Ledger entry.");
        }

        if (reviewCase.Status != PaymentReviewCaseStatus.Approved)
            return Error.Conflict("PaymentReviewCase.NotApproved",
                $"Payment Review Case must be Approved before resolution (current status: '{reviewCase.Status}').");

        if (reviewCase.TenantId is null || reviewCase.TenantId == Guid.Empty)
            return Error.Conflict("ManualCorrection.TenantMissing",
                "ManualCorrection case is missing TenantId.");

        if (reviewCase.AdjustmentLines is null || reviewCase.AdjustmentLines.Count < 2)
            return Error.Conflict("ManualCorrection.AdjustmentLinesMissing",
                "ManualCorrection case is missing immutable AdjustmentLines.");

        var accountIds = reviewCase.AdjustmentLines
            .Select(l => l.AccountId)
            .Distinct()
            .OrderBy(id => id)
            .ToArray();

        var accounts = await store.LockLedgerAccountsAsync(reviewCase.ProviderAccountId, accountIds, cancellationToken);
        var ledgerLines = ManualCorrectionAccountPolicy.ValidateAndBuildLedgerLines(
            reviewCase.TenantId.Value,
            reviewCase.ProviderAccountId,
            reviewCase.Amount.Currency,
            reviewCase.AdjustmentLines,
            accounts);
        if (ledgerLines.IsError) return ledgerLines.Errors;

        var now = clock.Now;
        var resolutionText = string.IsNullOrWhiteSpace(request.Resolution)
            ? $"Manual adjustment for review case {reviewCase.Id:D}"
            : request.Resolution.Trim();

        var resolved = reviewCase.ResolveManualCorrection(resolutionText, now);
        if (resolved.IsError) return resolved.Errors;

        var posting = LedgerPostingFactory.ManualAdjustment(
            Guid.CreateVersion7(),
            reviewCase.TenantId.Value,
            reviewCase.ProviderAccountId,
            reviewCase.Id,
            request.ActorUserId,
            resolutionText,
            ledgerLines.Value);
        if (posting.IsError) return posting.Errors;

        await store.UpdateReviewCaseAsync(reviewCase, cancellationToken);
        await store.FlushPendingRowsAsync(cancellationToken);

        var ledgerEntryId = await ledgerWriter.PostAsync(posting.Value, cancellationToken);

        await store.AddAuditAsync(
            reviewCase.TenantId,
            reviewCase.Id,
            "ManualCorrectionResolved",
            JsonSerializer.Serialize(new
            {
                caseId = reviewCase.Id,
                ledgerEntryId,
                providerAccountId = reviewCase.ProviderAccountId,
                amount = reviewCase.Amount.Amount,
                currency = reviewCase.Amount.Currency,
                lineCount = ledgerLines.Value.Count,
                actorUserId = request.ActorUserId,
                resolution = resolutionText
            }),
            now,
            cancellationToken);

        return new ResolveManualCorrectionResult(reviewCase.Id, ledgerEntryId, IsDuplicate: false);
    }
}
