namespace AlphaZero.Modules.Payments.Application.Analytics;

public sealed record ProductDailyPurchaseSlice(
    Guid TenantId,
    Guid ProviderAccountId,
    DateOnly Day);

public sealed record ProductDailyPurchaseAggregationRow(
    Guid ProductId,
    string SettlementCurrency,
    int PurchaseCount,
    decimal GrossAmount,
    decimal CommissionAmount,
    decimal NetAcademyAmount,
    int RefundCount,
    decimal RefundedGrossAmount,
    decimal RefundedCommissionAmount,
    decimal RefundedNetAcademyAmount);

public sealed record RebuildProductDailyPurchasesResult(
    int SlicesRebuilt,
    int RowsWritten,
    DateOnly? MinDay,
    DateOnly? MaxDay,
    DateTime RefreshedAt);

public sealed record RevenueAnalyticsRowDto(
    DateOnly Day,
    Guid TenantId,
    Guid ProviderAccountId,
    Guid ProductId,
    string SettlementCurrency,
    int PurchaseCount,
    decimal GrossAmount,
    decimal CommissionAmount,
    decimal NetAcademyAmount,
    int RefundCount,
    decimal RefundedGrossAmount,
    decimal RefundedCommissionAmount,
    decimal RefundedNetAcademyAmount,
    decimal NetGrossAmount,
    decimal NetCommissionAmount,
    decimal NetAcademyAfterRefundsAmount);

public sealed record RevenuePartitionTotalsDto(
    int PurchaseCount,
    decimal GrossAmount,
    decimal CommissionAmount,
    decimal NetAcademyAmount,
    int RefundCount,
    decimal RefundedGrossAmount,
    decimal RefundedCommissionAmount,
    decimal RefundedNetAcademyAmount,
    decimal NetGrossAmount,
    decimal NetCommissionAmount,
    decimal NetAcademyAfterRefundsAmount);

public sealed record RevenueAnalyticsResponseDto(
    Guid ProviderAccountId,
    string SettlementCurrency,
    Guid? TenantId,
    DateOnly FromDay,
    DateOnly ToDay,
    IReadOnlyList<RevenueAnalyticsRowDto> Rows,
    RevenuePartitionTotalsDto Totals);

public sealed record AnalyticsTransactionListItemDto(
    Guid PurchaseId,
    Guid TenantId,
    Guid UserId,
    Guid ProductId,
    string ItemTitle,
    Guid ProviderAccountId,
    Guid ProviderTransactionId,
    string ExternalPaymentId,
    decimal PresentmentAmount,
    string PresentmentCurrency,
    decimal SettlementAmount,
    string SettlementCurrency,
    decimal? FxRate,
    decimal ProviderFee,
    decimal CommissionShare,
    string Status,
    DateTime PaidAt,
    DateTime? RefundedAt,
    decimal RefundedGrossAmount,
    int RefundCount,
    int DisputeCount);

public sealed record AnalyticsTransactionsResponseDto(
    Guid ProviderAccountId,
    string SettlementCurrency,
    Guid? TenantId,
    int Page,
    int PageSize,
    int TotalCount,
    IReadOnlyList<AnalyticsTransactionListItemDto> Items);

public sealed record TransactionProviderMovementDto(
    Guid Id,
    string ExternalTransactionId,
    string Type,
    string Direction,
    decimal Amount,
    string Currency,
    decimal FeeAmount,
    DateTime OccurredAt,
    DateTime RecordedAt,
    string? ExternalObjectId);

public sealed record TransactionLedgerLineDto(
    Guid Id,
    Guid AccountId,
    string AccountRole,
    string Direction,
    decimal Amount,
    string Currency);

public sealed record TransactionLedgerEntryDto(
    Guid Id,
    string Type,
    DateTime PostedAt,
    DateTime? EffectiveAt,
    string? ExternalObjectId,
    string? Description,
    IReadOnlyList<TransactionLedgerLineDto> Lines);

public sealed record TransactionWebhookManifestDto(
    Guid EventId,
    string ProviderEventId,
    string EventType,
    string ProcessingStatus,
    DateTime ReceivedAt,
    DateTime? ProcessedAt,
    string? ArchiveState,
    string? ArchiveObjectKey,
    string? ContentHash,
    string? RawContentHash,
    DateTime? ArchivedAt);

public sealed record TransactionRefundDto(
    Guid Id,
    string Source,
    decimal Amount,
    string Currency,
    decimal ProviderFeeRefunded,
    string Status,
    string? ExternalRefundId,
    string? ReasonCode,
    string? Reason,
    DateTime CreatedAt,
    DateTime? CompletedAt);

public sealed record TransactionDisputeDto(
    Guid Id,
    string ExternalDisputeId,
    decimal Amount,
    string Currency,
    decimal ProviderDisputeFee,
    string Reason,
    string Status,
    string? OutcomeNotes,
    DateTime OpenedAt,
    DateTime? ResolvedAt);

public sealed record TransactionAuditLogDto(
    Guid Id,
    Guid EventId,
    string Action,
    Guid? ActorUserId,
    string? PayloadJson,
    DateTime OccurredAt);

public sealed record AnalyticsTransactionDetailDto(
    Guid PurchaseId,
    Guid TenantId,
    Guid UserId,
    Guid ProductId,
    Guid PriceId,
    Guid CheckoutSessionId,
    string ItemTitle,
    Guid ProviderAccountId,
    string ProviderName,
    string ExternalPaymentId,
    decimal PresentmentAmount,
    string PresentmentCurrency,
    decimal SettlementAmount,
    string SettlementCurrency,
    decimal? FxRate,
    decimal ProviderFee,
    decimal CommissionShare,
    string Status,
    DateTime PaidAt,
    DateTime? RefundedAt,
    TransactionProviderMovementDto ProviderTransaction,
    IReadOnlyList<TransactionLedgerEntryDto> LedgerEntries,
    IReadOnlyList<TransactionWebhookManifestDto> WebhookEvents,
    IReadOnlyList<TransactionRefundDto> Refunds,
    IReadOnlyList<TransactionDisputeDto> Disputes,
    IReadOnlyList<TransactionAuditLogDto> AuditLogs);

public sealed record RefundRateRowDto(
    Guid ProductId,
    int PurchaseCount,
    decimal GrossAmount,
    int RefundEventCount,
    decimal RefundedGrossAmount,
    decimal NetRefundRateByAmount,
    decimal RefundEventToPurchaseRatio);

public sealed record RefundRateAnalyticsResponseDto(
    Guid ProviderAccountId,
    string SettlementCurrency,
    Guid? TenantId,
    DateOnly FromDay,
    DateOnly ToDay,
    string ProviderName,
    bool SupportsProviderRefunds,
    string CohortSemantics,
    bool ExcludesUnappliedReturns,
    int TotalPurchaseCount,
    decimal TotalGrossAmount,
    int TotalRefundEventCount,
    decimal TotalRefundedGrossAmount,
    decimal NetRefundRateByAmount,
    decimal RefundEventToPurchaseRatio,
    IReadOnlyList<RefundRateRowDto> Products);

public sealed record TopProductRowDto(
    int Rank,
    Guid TenantId,
    Guid ProductId,
    string ProductTitle,
    int PurchaseCount,
    decimal GrossAmount,
    decimal RefundedGrossAmount,
    decimal NetGrossAmount,
    decimal CommissionAmount,
    decimal NetAcademyAmount,
    decimal NetAcademyAfterRefundsAmount);

public sealed record TopProductsAnalyticsResponseDto(
    Guid ProviderAccountId,
    string SettlementCurrency,
    Guid? TenantId,
    DateOnly FromDay,
    DateOnly ToDay,
    int Limit,
    IReadOnlyList<TopProductRowDto> Items);

public sealed record SettlementPositionAnalyticsDto(
    Guid TenantId,
    Guid ProviderAccountId,
    Guid PayableAccountId,
    string Currency,
    decimal LedgerBalance,
    decimal PendingRefundsPayable,
    decimal OpenRefundRequestsPayable,
    decimal ShortHoldAmount,
    decimal RollingReserveAmount,
    decimal UncoveredCaptureHoldAmount,
    decimal SettleableBalance,
    bool IsAccountBlocked,
    string? AccountBlockReason,
    short EffectiveShortHoldDays,
    decimal EffectiveReserveRate,
    short EffectiveDisputeHoldDays,
    DateTime? LastDailyReconciliationSyncedUntilUtc,
    decimal SettledToDate,
    DateTime? LastSettlementRecordedAtUtc,
    DateTime EvaluatedAtUtc);
