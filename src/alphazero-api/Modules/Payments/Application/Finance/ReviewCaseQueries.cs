using AlphaZero.Shared.Application;
using AlphaZero.Modules.Payments.Domain.Finance;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Finance;

public sealed record UnappliedTransactionSummary(
    Guid ProviderTransactionId,
    Guid ProviderAccountId,
    string ProviderName,
    string ExternalTransactionId,
    string? ExternalPaymentId,
    string? ExternalObjectId,
    string Type,
    string Direction,
    decimal OriginalAmount,
    decimal RemainingUnappliedBalance,
    decimal ApprovedUnresolvedAmount,
    string Currency,
    DateTime OccurredAt,
    DateTime RecordedAt,
    Guid? LinkedCheckoutSessionId,
    Guid? AttributableTenantId,
    string? Reason);

public sealed record UnappliedTransactionsPage(
    IReadOnlyList<UnappliedTransactionSummary> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record PaymentReviewCaseDto(
    Guid Id,
    Guid? TenantId,
    Guid ProviderAccountId,
    Guid? PayableAccountId,
    Guid? CheckoutSessionId,
    Guid? TargetUserId,
    Guid? TargetProductId,
    Guid? TargetPriceId,
    Guid? TargetProviderCurrencyRouteId,
    Guid? PurchaseId,
    Guid? ProviderTransactionId,
    Guid? ResolutionProviderTransactionId,
    decimal Amount,
    string Currency,
    string Type,
    string Status,
    Guid OpenedByUserId,
    Guid? ApprovedByUserId,
    string? ProviderSupportReference,
    string EvidenceReference,
    string? Resolution,
    DateTime CreatedAt,
    DateTime? ResolvedAt,
    IReadOnlyList<ManualAdjustmentLineDto>? AdjustmentLines = null);

public sealed record PaymentReviewCasesPage(
    IReadOnlyList<PaymentReviewCaseDto> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record ListUnappliedTransactions(
    Guid? TenantId = null,
    Guid? ProviderAccountId = null,
    bool OnlyWithRemainingBalance = true,
    int Page = 1,
    int PageSize = 25) : IQuery<UnappliedTransactionsPage>;

public sealed class ListUnappliedTransactionsHandler(IFinanceReviewStore store)
    : IRequestHandler<ListUnappliedTransactions, ErrorOr<UnappliedTransactionsPage>>
{
    public async Task<ErrorOr<UnappliedTransactionsPage>> Handle(
        ListUnappliedTransactions request,
        CancellationToken cancellationToken)
    {
        if (request.Page < 1 || request.PageSize is < 1 or > 100)
            return Error.Validation("Payments.Pagination", "Page must be >= 1 and PageSize must be between 1 and 100.");
        if (request.TenantId is { } tid && tid == Guid.Empty)
            return Error.Validation("Payments.Tenant", "TenantId filter cannot be empty.");
        if (request.ProviderAccountId is { } pid && pid == Guid.Empty)
            return Error.Validation("Payments.ProviderAccount", "ProviderAccountId filter cannot be empty.");

        return await store.ListUnappliedTransactionsAsync(
            request.TenantId,
            request.ProviderAccountId,
            request.OnlyWithRemainingBalance,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}

public sealed record ListReviewCases(
    Guid? TenantId = null,
    string? Status = null,
    string? Type = null,
    Guid? ProviderAccountId = null,
    int Page = 1,
    int PageSize = 25) : IQuery<PaymentReviewCasesPage>;

public sealed class ListReviewCasesHandler(IFinanceReviewStore store)
    : IRequestHandler<ListReviewCases, ErrorOr<PaymentReviewCasesPage>>
{
    public async Task<ErrorOr<PaymentReviewCasesPage>> Handle(
        ListReviewCases request,
        CancellationToken cancellationToken)
    {
        if (request.Page < 1 || request.PageSize is < 1 or > 100)
            return Error.Validation("Payments.Pagination", "Page must be >= 1 and PageSize must be between 1 and 100.");
        if (request.TenantId is { } tid && tid == Guid.Empty)
            return Error.Validation("Payments.Tenant", "TenantId filter cannot be empty.");
        if (request.ProviderAccountId is { } pid && pid == Guid.Empty)
            return Error.Validation("Payments.ProviderAccount", "ProviderAccountId filter cannot be empty.");

        PaymentReviewCaseStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (!Enum.TryParse<PaymentReviewCaseStatus>(request.Status.Trim(), ignoreCase: true, out var statusValue))
                return Error.Validation("PaymentReviewCase.Status", "Invalid PaymentReviewCase status filter.");
            parsedStatus = statusValue;
        }

        PaymentReviewCaseType? parsedType = null;
        if (!string.IsNullOrWhiteSpace(request.Type))
        {
            if (!Enum.TryParse<PaymentReviewCaseType>(request.Type.Trim(), ignoreCase: true, out var typeValue))
                return Error.Validation("PaymentReviewCase.Type", "Invalid PaymentReviewCase type filter.");
            parsedType = typeValue;
        }

        return await store.ListReviewCasesAsync(
            request.TenantId,
            parsedStatus,
            parsedType,
            request.ProviderAccountId,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}

public sealed record GetReviewCase(Guid CaseId, Guid? TenantId = null) : IQuery<PaymentReviewCaseDto>;

public sealed class GetReviewCaseHandler(IFinanceReviewStore store)
    : IRequestHandler<GetReviewCase, ErrorOr<PaymentReviewCaseDto>>
{
    public async Task<ErrorOr<PaymentReviewCaseDto>> Handle(
        GetReviewCase request,
        CancellationToken cancellationToken)
    {
        if (request.CaseId == Guid.Empty)
            return Error.Validation("PaymentReviewCase.Identity", "CaseId is required.");

        var reviewCase = await store.GetReviewCaseDtoAsync(request.CaseId, cancellationToken);
        if (reviewCase is null)
            return Error.NotFound("PaymentReviewCase.NotFound", "Payment Review Case was not found.");

        if (request.TenantId is { } tenantId && tenantId != Guid.Empty && reviewCase.TenantId != tenantId)
            return Error.Forbidden("PaymentReviewCase.TenantMismatch",
                "Payment Review Case does not belong to the requested tenant.");

        return reviewCase;
    }
}
