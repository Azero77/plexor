using System.Text.Json;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Checkout;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Purchases;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

internal static class PaymentsPersistenceHelpers
{
    public static async Task LockMovementIdentityAsync(
        AppDbContext context,
        Guid providerAccountId,
        string externalTransactionId,
        CancellationToken cancellationToken)
    {
        if (context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Provider movement identity lock requires an ambient transaction.");

        var connection = (NpgsqlConnection)context.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = (NpgsqlTransaction)context.Database.CurrentTransaction.GetDbTransaction();
        command.CommandText = "SELECT pg_advisory_xact_lock(hashtextextended(@identity, 0));";
        command.Parameters.AddWithValue("identity", $"{providerAccountId:D}:{externalTransactionId}");
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static Task EnsureAcademyPayableAccountAsync(
        AppDbContext context,
        Guid tenantId,
        Guid providerAccountId,
        string currency,
        DateTime now,
        CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Payments"."LedgerAccounts"
                ("Id", "Name", "Role", "Type", "Currency", "TenantId", "ProviderAccountId", "IsActive", "CreatedAt")
            VALUES
                ({Guid.CreateVersion7()}, 'Academy Payable', 'AcademyPayable', 'Liability', {currency}, {tenantId}, {providerAccountId}, true, {PaymentTimestamps.NormalizeUtc(now)})
            ON CONFLICT ("TenantId", "ProviderAccountId", "Currency")
                WHERE "Role" = 'AcademyPayable'
            DO NOTHING;
            """, cancellationToken);

    public static Task EnsureBankLedgerAccountAsync(
        AppDbContext context,
        string currency,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var normalizedCurrency = currency.Trim().ToUpperInvariant();
        return context.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Payments"."LedgerAccounts"
                ("Id", "Name", "Role", "Type", "Currency", "TenantId", "ProviderAccountId", "IsActive", "CreatedAt")
            VALUES
                ({Guid.CreateVersion7()}, {$"Bank Account ({normalizedCurrency})"}, 'Bank', 'Asset', {normalizedCurrency}, NULL, NULL, true, {PaymentTimestamps.NormalizeUtc(now)})
            ON CONFLICT ("Role", "Currency")
                WHERE "ProviderAccountId" IS NULL AND "TenantId" IS NULL
            DO NOTHING;
            """, cancellationToken);
    }

    public static async Task<Guid> AddAuditAsync(
        AppDbContext context,
        Guid? tenantId,
        Guid aggregateId,
        string action,
        string payloadJson,
        DateTime occurredAt,
        CancellationToken cancellationToken)
    {
        var auditId = Guid.NewGuid();
        await context.PaymentsAuditLogs.AddAsync(new PaymentsAuditLogDataModel
        {
            Id = auditId,
            EventId = Guid.NewGuid(),
            TenantId = tenantId,
            AggregateId = aggregateId,
            Action = action,
            Payload = payloadJson,
            OccurredAt = PaymentTimestamps.NormalizeUtc(occurredAt)
        }, cancellationToken);
        return auditId;
    }

    public static async Task AddReconciliationFindingAsync(
        AppDbContext context,
        Guid? providerAccountId,
        string runKind,
        string severity,
        string findingKind,
        Guid? aggregateId,
        string detail,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var normalizedNow = PaymentTimestamps.NormalizeUtc(now);
        var runId = Guid.CreateVersion7();
        await context.ReconciliationRuns.AddAsync(new ReconciliationRunDataModel
        {
            Id = runId,
            ProviderAccountId = providerAccountId,
            Kind = runKind,
            StartedAt = normalizedNow,
            FinishedAt = normalizedNow,
            Status = "Completed",
            Counts = JsonSerializer.Serialize(new { findings = 1 }),
            TriggeredBy = "webhook"
        }, cancellationToken);

        var trimmedDetail = detail.Length > 1024 ? detail[..1024] : detail;
        await context.ReconciliationFindings.AddAsync(new ReconciliationFindingDataModel
        {
            Id = Guid.CreateVersion7(),
            RunId = runId,
            Severity = severity,
            Kind = findingKind,
            AggregateId = aggregateId,
            Detail = trimmedDetail
        }, cancellationToken);
    }

    public static async Task UpdateCheckoutSessionTripwiredAsync(
        AppDbContext context,
        CheckoutSession session,
        CancellationToken cancellationToken)
    {
        if (session.ExpectedPreviousStatus is not { } expectedPrev)
            return;

        var expectedStatus = expectedPrev.ToString();
        var nextStatus = session.Status.ToString();
        var affected = await context.CheckoutSessions
            .Where(row => row.Id == session.Id && row.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, nextStatus)
                .SetProperty(row => row.CompletedAt, session.CompletedAt)
                .SetProperty(row => row.ExpiredAt, session.ExpiredAt),
                cancellationToken);

        if (affected != 1)
        {
            throw new InvalidOperationException(
                $"CheckoutSession {session.Id} transition from '{expectedStatus}' to '{nextStatus}' affected {affected} rows.");
        }
    }

    public static ProviderTransactionDataModel ToDataModel(ProviderTransaction movement) => new()
    {
        Id = movement.Id,
        ProviderAccountId = movement.ProviderAccountId,
        WebhookEventId = movement.WebhookEventId,
        ExternalTransactionId = movement.ExternalTransactionId,
        ExternalPaymentId = movement.ExternalPaymentId,
        ExternalObjectId = movement.ExternalObjectId,
        Type = movement.Type.ToString(),
        Direction = movement.Direction.ToString(),
        Amount = movement.Amount.Amount,
        Currency = movement.Amount.Currency,
        FeeAmount = movement.Fee.Amount,
        OccurredAt = PaymentTimestamps.NormalizeUtc(movement.OccurredAt),
        RecordedAt = PaymentTimestamps.NormalizeUtc(movement.RecordedAt)
    };

    public static ProviderTransaction ToDomain(ProviderTransactionDataModel row) =>
        ProviderTransaction.Record(
            row.Id,
            row.ProviderAccountId,
            row.WebhookEventId,
            row.ExternalTransactionId,
            row.ExternalPaymentId,
            row.ExternalObjectId,
            Enum.Parse<ProviderTransactionType>(row.Type),
            Enum.Parse<ProviderTransactionDirection>(row.Direction),
            Money.Create(row.Amount, row.Currency).Value,
            Money.Create(row.FeeAmount, row.Currency, allowZero: true).Value,
            row.OccurredAt,
            row.RecordedAt).Value;

    public static PurchaseDataModel ToDataModel(Purchase purchase) => new()
    {
        Id = purchase.Id,
        TenantId = purchase.TenantId,
        UserId = purchase.UserId,
        ProductId = purchase.ProductId,
        PriceId = purchase.PriceId,
        CheckoutSessionId = purchase.CheckoutSessionId,
        ProviderAccountId = purchase.ProviderAccountId,
        ProviderTransactionId = purchase.ProviderTransactionId,
        ItemTitle = purchase.ItemTitle,
        PresentmentAmount = purchase.PresentmentAmount.Amount,
        PresentmentCurrency = purchase.PresentmentAmount.Currency,
        SettlementAmount = purchase.SettlementAmount.Amount,
        SettlementCurrency = purchase.SettlementAmount.Currency,
        FxRate = purchase.FxRate,
        ProviderFee = purchase.ProviderFee.Amount,
        CommissionShare = purchase.CommissionShare,
        ExternalPaymentId = purchase.ExternalPaymentId,
        Status = purchase.Status.ToString(),
        PaidAt = PaymentTimestamps.NormalizeUtc(purchase.PaidAt),
        RefundedAt = purchase.RefundedAt is { } ra ? PaymentTimestamps.NormalizeUtc(ra) : null
    };

    public static Purchase ToDomain(PurchaseDataModel row) =>
        Purchase.Reconstitute(
            row.Id,
            row.TenantId,
            row.UserId,
            row.ProductId,
            row.PriceId,
            row.CheckoutSessionId,
            row.ProviderAccountId,
            row.ProviderTransactionId,
            row.ItemTitle,
            Money.Create(row.PresentmentAmount, row.PresentmentCurrency).Value,
            Money.Create(row.SettlementAmount, row.SettlementCurrency).Value,
            row.FxRate,
            Money.Create(row.ProviderFee, row.SettlementCurrency, allowZero: true).Value,
            row.CommissionShare,
            row.ExternalPaymentId,
            Enum.Parse<PurchaseStatus>(row.Status),
            PaymentTimestamps.NormalizeUtc(row.PaidAt),
            row.RefundedAt is { } ra ? PaymentTimestamps.NormalizeUtc(ra) : null);

    public static CheckoutSession ToDomain(CheckoutSessionDataModel row) =>
        CheckoutSession.Reconstitute(
            row.Id,
            row.TenantId,
            row.UserId,
            row.ProductId,
            row.PriceId,
            row.ProviderCurrencyRouteId,
            Enum.Parse<CheckoutSessionStatus>(row.Status),
            row.ExternalCheckoutId,
            row.CreatedAt,
            row.CompletedAt,
            row.ExpiredAt);
}
