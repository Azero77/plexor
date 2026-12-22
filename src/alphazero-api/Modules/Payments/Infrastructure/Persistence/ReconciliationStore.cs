using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure.Persistence.Generated.Entities;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Persistence;

public sealed class ReconciliationStore(AppDbContext context) : IReconciliationStore
{
    public async Task<IReadOnlyList<ReconciliationAccountTarget>> ListActiveOrDegradedAccountsAsync(
        string? providerName,
        Guid? providerAccountId,
        CancellationToken cancellationToken)
    {
        var active = nameof(ProviderAccountStatus.Active);
        var degraded = nameof(ProviderAccountStatus.Degraded);

        var query = context.ProviderAccounts.AsNoTracking()
            .Where(a => a.Status == active || a.Status == degraded);

        if (!string.IsNullOrWhiteSpace(providerName))
            query = query.Where(a => a.ProviderName == providerName);

        if (providerAccountId is { } id && id != Guid.Empty)
            query = query.Where(a => a.Id == id);

        return await query
            .OrderBy(a => a.CreatedAt)
            .Select(a => new ReconciliationAccountTarget(a.Id, a.ProviderName))
            .ToListAsync(cancellationToken);
    }

    public async Task CreateRunAsync(
        Guid runId,
        Guid? providerAccountId,
        ReconciliationRunKind kind,
        DateTime startedAt,
        string triggeredBy,
        CancellationToken cancellationToken)
    {
        context.ReconciliationRuns.Add(new ReconciliationRunDataModel
        {
            Id = runId,
            ProviderAccountId = providerAccountId,
            Kind = kind.ToString(),
            StartedAt = PaymentTimestamps.NormalizeUtc(startedAt),
            FinishedAt = null,
            Status = nameof(ReconciliationRunStatus.Running),
            Counts = null,
            TriggeredBy = Truncate(triggeredBy, 64)
        });

        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task CompleteRunAsync(
        Guid runId,
        ReconciliationRunStatus status,
        DateTime finishedAt,
        string? countsJson,
        CancellationToken cancellationToken)
    {
        var running = nameof(ReconciliationRunStatus.Running);
        var nextStatus = status.ToString();
        var utcFinishedAt = PaymentTimestamps.NormalizeUtc(finishedAt);

        var affected = await context.ReconciliationRuns
            .Where(r => r.Id == runId && r.Status == running)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(r => r.Status, nextStatus)
                .SetProperty(r => r.FinishedAt, utcFinishedAt)
                .SetProperty(r => r.Counts, countsJson),
                cancellationToken);

        if (affected != 1)
        {
            throw new InvalidOperationException(
                $"ReconciliationRun {runId} transition from '{running}' to '{nextStatus}' affected {affected} rows.");
        }
    }

    public async Task AddFindingsAsync(
        Guid runId,
        IReadOnlyList<NewReconciliationFinding> findings,
        CancellationToken cancellationToken)
    {
        if (findings.Count == 0)
            return;

        foreach (var finding in findings)
        {
            context.ReconciliationFindings.Add(new ReconciliationFindingDataModel
            {
                Id = Guid.CreateVersion7(),
                RunId = runId,
                Severity = finding.Severity.ToString(),
                Kind = Truncate(finding.Kind, 64),
                AggregateId = finding.AggregateId,
                Detail = Truncate(finding.Detail, 1024),
                ResolvedAt = null,
                ResolvedByUserId = null
            });
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<Guid> RecordAnomalyRunAsync(
        Guid providerAccountId,
        ReconciliationRunKind kind,
        string triggeredBy,
        IReadOnlyList<NewReconciliationFinding> findings,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var utcNow = PaymentTimestamps.NormalizeUtc(now);
        var runId = Guid.CreateVersion7();

        context.ReconciliationRuns.Add(new ReconciliationRunDataModel
        {
            Id = runId,
            ProviderAccountId = providerAccountId,
            Kind = kind.ToString(),
            StartedAt = utcNow,
            FinishedAt = utcNow,
            Status = nameof(ReconciliationRunStatus.Completed),
            Counts = JsonSerializer.Serialize(new { findingsCount = findings.Count, anomalyOnly = true }),
            TriggeredBy = Truncate(triggeredBy, 64)
        });

        foreach (var finding in findings)
        {
            context.ReconciliationFindings.Add(new ReconciliationFindingDataModel
            {
                Id = Guid.CreateVersion7(),
                RunId = runId,
                Severity = finding.Severity.ToString(),
                Kind = Truncate(finding.Kind, 64),
                AggregateId = finding.AggregateId ?? providerAccountId,
                Detail = Truncate(finding.Detail, 1024),
                ResolvedAt = null,
                ResolvedByUserId = null
            });
        }

        await context.SaveChangesAsync(cancellationToken);
        return runId;
    }

    public async Task<bool> HasUnresolvedCriticalHealthOrDriftFindingsAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var critical = nameof(ReconciliationFindingSeverity.Critical);
        var health = nameof(ReconciliationRunKind.ProviderHealth);
        var ledgerVsProvider = nameof(ReconciliationRunKind.LedgerVsProvider);

        return await context.ReconciliationFindings.AsNoTracking()
            .AnyAsync(f =>
                f.ResolvedAt == null
                && f.Severity == critical
                && (f.Run.Kind == health || f.Run.Kind == ledgerVsProvider)
                && (f.Run.ProviderAccountId == providerAccountId || f.AggregateId == providerAccountId),
                cancellationToken);
    }

    public async Task<DateTime?> GetLastSyncedUntilAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var ledgerVsProvider = nameof(ReconciliationRunKind.LedgerVsProvider);
        var completed = nameof(ReconciliationRunStatus.Completed);

        var lastCounts = await context.ReconciliationRuns
            .FromSqlInterpolated($"""
                SELECT *
                FROM "Payments"."ReconciliationRuns"
                WHERE "ProviderAccountId" = {providerAccountId}
                  AND "Kind" = {ledgerVsProvider}
                  AND "Status" = {completed}
                  AND "Counts" IS NOT NULL
                  AND (
                    ("Counts" ? 'syncedUntil' AND jsonb_typeof("Counts" -> 'syncedUntil') = 'string')
                    OR ("Counts" ? 'SyncedUntil' AND jsonb_typeof("Counts" -> 'SyncedUntil') = 'string')
                  )
                ORDER BY COALESCE("FinishedAt", "StartedAt") DESC
                LIMIT 1
                """)
            .AsNoTracking()
            .Select(r => r.Counts)
            .FirstOrDefaultAsync(cancellationToken);

        return TryExtractSyncedUntil(lastCounts, out var syncedUntil) ? syncedUntil : null;
    }

    public async Task<IReadOnlyDictionary<string, decimal>> GetLedgerProviderAssetBalancesAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var rows = await context.LedgerAccounts.AsNoTracking()
            .Where(a => a.ProviderAccountId == providerAccountId && a.Role == "ProviderAsset")
            .Select(a => new
            {
                a.Currency,
                Balance = a.LedgerLines.Sum(l => l.Direction == "Debit" ? l.Amount : -l.Amount)
            })
            .ToListAsync(cancellationToken);

        var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var row in rows)
            result[row.Currency] = row.Balance;

        return result;
    }

    public async Task<ReconciliationRunDto?> GetRunAsync(Guid runId, CancellationToken cancellationToken) =>
        await context.ReconciliationRuns.AsNoTracking()
            .Where(r => r.Id == runId)
            .Select(r => new ReconciliationRunDto(
                r.Id,
                r.ProviderAccountId,
                r.ProviderAccount != null ? r.ProviderAccount.ProviderName : null,
                r.Kind,
                r.StartedAt,
                r.FinishedAt,
                r.Status,
                r.Counts,
                r.TriggeredBy,
                r.ReconciliationFindings.Count))
            .SingleOrDefaultAsync(cancellationToken);

    public async Task<ReconciliationRunPage> ListRunsAsync(
        Guid? providerAccountId,
        ReconciliationRunKind? kind,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.ReconciliationRuns.AsNoTracking();

        if (providerAccountId is { } accountId && accountId != Guid.Empty)
            query = query.Where(r => r.ProviderAccountId == accountId);

        if (kind is { } runKind)
        {
            var kindName = runKind.ToString();
            query = query.Where(r => r.Kind == kindName);
        }

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(r => r.StartedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new ReconciliationRunDto(
                r.Id,
                r.ProviderAccountId,
                r.ProviderAccount != null ? r.ProviderAccount.ProviderName : null,
                r.Kind,
                r.StartedAt,
                r.FinishedAt,
                r.Status,
                r.Counts,
                r.TriggeredBy,
                r.ReconciliationFindings.Count))
            .ToListAsync(cancellationToken);

        return new ReconciliationRunPage(items, total, page, pageSize);
    }

    public async Task<ReconciliationFindingPage> ListFindingsAsync(
        Guid? runId,
        Guid? providerAccountId,
        ReconciliationFindingSeverity? severity,
        bool? unresolvedOnly,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        var query = context.ReconciliationFindings.AsNoTracking();

        if (runId is { } rId && rId != Guid.Empty)
            query = query.Where(f => f.RunId == rId);

        if (providerAccountId is { } accountId && accountId != Guid.Empty)
            query = query.Where(f => f.Run.ProviderAccountId == accountId || f.AggregateId == accountId);

        if (severity is { } sev)
        {
            var sevName = sev.ToString();
            query = query.Where(f => f.Severity == sevName);
        }

        if (unresolvedOnly == true)
            query = query.Where(f => f.ResolvedAt == null);
        else if (unresolvedOnly == false)
            query = query.Where(f => f.ResolvedAt != null);

        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(f => f.Run.StartedAt)
            .ThenBy(f => f.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(f => new ReconciliationFindingDto(
                f.Id,
                f.RunId,
                f.Run.ProviderAccountId,
                f.Run.Kind,
                f.Severity,
                f.Kind,
                f.AggregateId,
                f.Detail,
                f.ResolvedAt,
                f.ResolvedByUserId))
            .ToListAsync(cancellationToken);

        return new ReconciliationFindingPage(items, total, page, pageSize);
    }

    public async Task<ReconciliationFindingDto?> ResolveFindingAsync(
        Guid findingId,
        Guid resolvedByUserId,
        DateTime resolvedAt,
        CancellationToken cancellationToken)
    {
        var utcResolvedAt = PaymentTimestamps.NormalizeUtc(resolvedAt);
        await context.ReconciliationFindings
            .Where(f => f.Id == findingId && f.ResolvedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(f => f.ResolvedAt, utcResolvedAt)
                .SetProperty(f => f.ResolvedByUserId, resolvedByUserId),
                cancellationToken);

        return await context.ReconciliationFindings.AsNoTracking()
            .Where(f => f.Id == findingId)
            .Select(f => new ReconciliationFindingDto(
                f.Id,
                f.RunId,
                f.Run.ProviderAccountId,
                f.Run.Kind,
                f.Severity,
                f.Kind,
                f.AggregateId,
                f.Detail,
                f.ResolvedAt,
                f.ResolvedByUserId))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, StoredMovementSnapshot>> FindMovementsByExternalIdsAsync(
        Guid providerAccountId,
        IReadOnlyCollection<string> externalTransactionIds,
        CancellationToken cancellationToken)
    {
        if (externalTransactionIds.Count == 0)
            return new Dictionary<string, StoredMovementSnapshot>(StringComparer.Ordinal);

        var distinctIds = externalTransactionIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (distinctIds.Length == 0)
            return new Dictionary<string, StoredMovementSnapshot>(StringComparer.Ordinal);

        var rows = await context.ProviderTransactions.AsNoTracking()
            .Where(tx => tx.ProviderAccountId == providerAccountId && distinctIds.Contains(tx.ExternalTransactionId))
            .Select(tx => new
            {
                tx.Id,
                tx.ExternalTransactionId,
                tx.Type,
                tx.Direction,
                tx.Amount,
                tx.Currency,
                tx.FeeAmount,
                tx.ExternalObjectId,
                tx.ExternalPaymentId
            })
            .ToListAsync(cancellationToken);

        return rows.ToDictionary(
            r => r.ExternalTransactionId,
            r => new StoredMovementSnapshot(
                r.Id,
                r.ExternalTransactionId,
                Enum.Parse<ProviderTransactionType>(r.Type),
                Enum.Parse<ProviderTransactionDirection>(r.Direction),
                r.Amount,
                r.Currency,
                r.FeeAmount,
                r.ExternalObjectId,
                r.ExternalPaymentId),
            StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<StalePendingCheckoutSnapshot>> ListPendingCheckoutSessionsForProviderAsync(
        Guid providerAccountId,
        DateTime createdBeforeUtc,
        int limit,
        CancellationToken cancellationToken)
    {
        var cutoff = PaymentTimestamps.NormalizeUtc(createdBeforeUtc);
        var cappedLimit = Math.Clamp(limit, 1, 200);

        return await (
            from s in context.CheckoutSessions.AsNoTracking()
            join r in context.ProviderCurrencyRoutes.AsNoTracking() on s.ProviderCurrencyRouteId equals r.Id
            where r.ProviderAccountId == providerAccountId
                  && s.Status == "Pending"
                  && s.CreatedAt <= cutoff
            orderby s.CreatedAt
            select new StalePendingCheckoutSnapshot(s.Id, s.ExternalCheckoutId, s.CreatedAt))
            .Take(cappedLimit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<string>> ListEnabledRouteCurrenciesAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken) =>
        await context.ProviderCurrencyRoutes.AsNoTracking()
            .Where(r => r.ProviderAccountId == providerAccountId && r.IsEnabled)
            .Select(r => r.SettlementCurrency)
            .Distinct()
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlySet<string>> ListUnresolvedUnappliedCaptureDisputeIdsAsync(
        Guid providerAccountId,
        CancellationToken cancellationToken)
    {
        var kind = UnappliedCaptureDisputeFinding.Kind;
        var details = await context.ReconciliationFindings.AsNoTracking()
            .Where(f => f.ResolvedAt == null
                        && f.Kind == kind
                        && f.Run.ProviderAccountId == providerAccountId)
            .Select(f => f.Detail)
            .ToListAsync(cancellationToken);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var detail in details)
        {
            if (UnappliedCaptureDisputeFinding.TryExtractDisputeId(detail, out var disputeId))
                ids.Add(disputeId);
        }

        return ids;
    }

    public async Task<int> AutoResolveUnappliedCaptureDisputeFindingsAsync(
        Guid providerAccountId,
        IReadOnlyCollection<string> disputeIds,
        DateTime resolvedAt,
        CancellationToken cancellationToken)
    {
        if (disputeIds.Count == 0)
            return 0;

        var targetIds = disputeIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);
        if (targetIds.Count == 0)
            return 0;

        var kind = UnappliedCaptureDisputeFinding.Kind;
        var candidates = await context.ReconciliationFindings.AsNoTracking()
            .Where(f => f.ResolvedAt == null
                        && f.Kind == kind
                        && f.Run.ProviderAccountId == providerAccountId)
            .Select(f => new { f.Id, f.Detail })
            .ToListAsync(cancellationToken);

        var matchingFindingIds = candidates
            .Where(c => UnappliedCaptureDisputeFinding.TryExtractDisputeId(c.Detail, out var id)
                        && targetIds.Contains(id))
            .Select(c => c.Id)
            .ToArray();

        if (matchingFindingIds.Length == 0)
            return 0;

        var utcResolvedAt = PaymentTimestamps.NormalizeUtc(resolvedAt);
        var systemActorId = UnappliedCaptureDisputeFinding.SystemReconcilerActorId;
        return await context.ReconciliationFindings
            .Where(f => matchingFindingIds.Contains(f.Id) && f.ResolvedAt == null)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(f => f.ResolvedAt, utcResolvedAt)
                    .SetProperty(f => f.ResolvedByUserId, systemActorId),
                cancellationToken);
    }

    public async Task<int> EscalateStaleUnappliedCaptureDisputeFindingsAsync(
        Guid providerAccountId,
        Guid currentRunId,
        DateTime cycleStartedAtUtc,
        DateTime escalatedAtUtc,
        CancellationToken cancellationToken)
    {
        var warning = nameof(ReconciliationFindingSeverity.Warning);
        var critical = nameof(ReconciliationFindingSeverity.Critical);
        var kind = UnappliedCaptureDisputeFinding.Kind;
        var cutoff = PaymentTimestamps.NormalizeUtc(cycleStartedAtUtc);
        var utcEscalatedAt = PaymentTimestamps.NormalizeUtc(escalatedAtUtc);
        var systemActorId = UnappliedCaptureDisputeFinding.SystemReconcilerActorId;

        var staleWarnings = await context.ReconciliationFindings.AsNoTracking()
            .Where(f => f.ResolvedAt == null
                        && f.Severity == warning
                        && f.Kind == kind
                        && f.Run.ProviderAccountId == providerAccountId
                        && f.Run.FinishedAt != null
                        && f.Run.FinishedAt < cutoff)
            .OrderBy(f => f.Run.StartedAt)
            .Select(f => new { f.Id, f.AggregateId, f.Detail })
            .ToListAsync(cancellationToken);

        if (staleWarnings.Count == 0)
            return 0;

        var existingCriticalDetails = await context.ReconciliationFindings.AsNoTracking()
            .Where(f => f.ResolvedAt == null
                        && f.Severity == critical
                        && f.Kind == kind
                        && f.Run.ProviderAccountId == providerAccountId)
            .Select(f => f.Detail)
            .ToListAsync(cancellationToken);

        var openCriticalKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in existingCriticalDetails)
        {
            if (UnappliedCaptureDisputeFinding.TryExtractDisputeId(d, out var critDisputeId))
                openCriticalKeys.Add(critDisputeId);
        }

        // Resolve superseded Warning findings (ReconciliationFindings rows are immutable except for a single resolution stamp).
        var staleIds = staleWarnings.Select(w => w.Id).ToArray();
        await context.ReconciliationFindings
            .Where(f => staleIds.Contains(f.Id) && f.ResolvedAt == null && f.Severity == warning)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(f => f.ResolvedAt, utcEscalatedAt)
                    .SetProperty(f => f.ResolvedByUserId, systemActorId),
                cancellationToken);

        var escalatedCount = 0;
        var seenInBatch = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stale in staleWarnings)
        {
            var hasKey = UnappliedCaptureDisputeFinding.TryExtractDisputeId(stale.Detail, out var disputeId);
            if (hasKey && (!seenInBatch.Add(disputeId) || openCriticalKeys.Contains(disputeId)))
                continue;

            context.ReconciliationFindings.Add(new ReconciliationFindingDataModel
            {
                Id = Guid.CreateVersion7(),
                RunId = currentRunId,
                Severity = critical,
                Kind = kind,
                AggregateId = stale.AggregateId,
                Detail = Truncate(UnappliedCaptureDisputeFinding.FormatEscalatedDetail(stale.Detail, stale.Id), 1024),
                ResolvedAt = null,
                ResolvedByUserId = null
            });
            escalatedCount++;
        }

        if (escalatedCount > 0)
            await context.SaveChangesAsync(cancellationToken);

        return escalatedCount;
    }

    private static bool TryExtractSyncedUntil(string? countsJson, out DateTime syncedUntil)
    {
        syncedUntil = default;
        if (string.IsNullOrWhiteSpace(countsJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(countsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            if ((doc.RootElement.TryGetProperty("syncedUntil", out var prop)
                 || doc.RootElement.TryGetProperty("SyncedUntil", out prop))
                && prop.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(prop.GetString(), out var parsed))
            {
                syncedUntil = PaymentTimestamps.NormalizeUtc(parsed);
                return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
