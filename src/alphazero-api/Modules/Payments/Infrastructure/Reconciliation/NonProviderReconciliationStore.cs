using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Reconciliation;
using AlphaZero.Modules.Payments.Domain;
using AlphaZero.Modules.Payments.Domain.Ledger;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Modules.Payments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Payments.Infrastructure.Reconciliation;

public sealed class NonProviderReconciliationStore(AppDbContext context) : INonProviderReconciliationStore
{
    public async Task<LedgerInternalSnapshot> LoadLedgerInternalSnapshotAsync(
        Guid? providerAccountId,
        CancellationToken cancellationToken)
    {
        var entriesQuery = context.LedgerEntries.AsNoTracking();
        var txQuery = context.ProviderTransactions.AsNoTracking();

        if (providerAccountId is { } accountId && accountId != Guid.Empty)
        {
            entriesQuery = entriesQuery.Where(e => e.ProviderAccountId == accountId);
            txQuery = txQuery.Where(t => t.ProviderAccountId == accountId);
        }

        var entries = await entriesQuery
            .OrderBy(e => e.PostedAt)
            .Select(e => new
            {
                e.Id,
                e.Type,
                e.TenantId,
                e.ProviderAccountId,
                e.ProviderTransactionId,
                ProviderTransactionExists = e.ProviderTransactionId == null
                    || context.ProviderTransactions.Any(t => t.Id == e.ProviderTransactionId),
                Lines = e.LedgerLines.Select(l => new LedgerLineSnapshot(
                    l.Id,
                    l.EntryId,
                    l.AccountId,
                    l.Direction,
                    l.Amount,
                    l.Currency,
                    l.TenantId,
                    l.Account.TenantId,
                    l.Account.Role,
                    true)).ToList()
            })
            .ToListAsync(cancellationToken);

        var entrySnapshots = entries
            .Select(e => new LedgerEntrySnapshot(
                e.Id,
                e.Type,
                e.TenantId,
                e.ProviderAccountId,
                e.ProviderTransactionId,
                e.ProviderTransactionExists,
                e.Lines))
            .ToArray();

        var orphanLines = await context.LedgerLines.AsNoTracking()
            .Where(l => !context.LedgerEntries.Any(e => e.Id == l.EntryId))
            .Select(l => new LedgerLineSnapshot(
                l.Id,
                l.EntryId,
                l.AccountId,
                l.Direction,
                l.Amount,
                l.Currency,
                l.TenantId,
                null,
                null,
                context.LedgerAccounts.Any(a => a.Id == l.AccountId)))
            .ToListAsync(cancellationToken);

        var transactions = await txQuery
            .OrderBy(t => t.OccurredAt)
            .Select(t => new ProviderTransactionLedgerSnapshot(
                t.Id,
                t.ProviderAccountId,
                t.ExternalTransactionId,
                t.Type,
                t.Direction,
                t.Amount,
                t.Currency,
                t.FeeAmount,
                t.OccurredAt,
                t.LedgerEntries.Select(e => e.Type).ToList()))
            .ToListAsync(cancellationToken);

        return new LedgerInternalSnapshot(entrySnapshots, transactions, orphanLines);
    }

    public async Task<IReadOnlyList<MirrorProductSnapshot>> ListProductMirrorsAsync(
        Guid? tenantId,
        CancellationToken cancellationToken)
    {
        var query = context.Products.AsNoTracking();
        if (tenantId is { } tid && tid != Guid.Empty)
            query = query.Where(p => p.TenantId == tid);

        return await query
            .OrderBy(p => p.TenantId)
            .ThenBy(p => p.ItemId)
            .Select(p => new MirrorProductSnapshot(
                p.Id,
                p.TenantId,
                p.ItemType,
                p.ItemId,
                p.TargetResourceArn,
                p.SourceAvailability,
                p.SourceVersion))
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PendingSessionSnapshot>> ListPendingCheckoutSessionsAsync(
        Guid? providerAccountId,
        DateTime createdBeforeUtc,
        CancellationToken cancellationToken)
    {
        var cutoff = PaymentTimestamps.NormalizeUtc(createdBeforeUtc);

        var query = from s in context.CheckoutSessions.AsNoTracking()
                    join r in context.ProviderCurrencyRoutes.AsNoTracking()
                        on s.ProviderCurrencyRouteId equals r.Id
                    where s.Status == "Pending" && s.CreatedAt <= cutoff
                    select new { Session = s, Route = r };

        if (providerAccountId is { } accountId && accountId != Guid.Empty)
            query = query.Where(x => x.Route.ProviderAccountId == accountId);

        return await query
            .OrderBy(x => x.Session.CreatedAt)
            .Select(x => new PendingSessionSnapshot(
                x.Session.Id,
                x.Session.TenantId,
                x.Route.ProviderAccountId,
                x.Session.ExternalCheckoutId,
                x.Session.CreatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<UnappliedReceiptsSnapshot> LoadUnappliedReceiptsSnapshotAsync(
        Guid? providerAccountId,
        CancellationToken cancellationToken)
    {
        var unappliedReceiptType = nameof(LedgerEntryType.UnappliedReceipt);
        var applyUnappliedType = nameof(LedgerEntryType.ApplyUnappliedFunds);
        var returnUnappliedType = nameof(LedgerEntryType.ReturnUnappliedFunds);
        var unappliedRole = nameof(LedgerAccountRole.UnappliedFunds);

        var txQuery = context.ProviderTransactions.AsNoTracking()
            .Where(t => t.LedgerEntries.Any(e => e.Type == unappliedReceiptType));

        var casesQuery = context.PaymentReviewCases.AsNoTracking()
            .Where(c => (c.Type == "UnappliedReturn" || c.Type == "ApplyUnappliedFunds")
                        && (c.Status == "Open" || c.Status == "Approved"));

        var accountsQuery = context.LedgerAccounts.AsNoTracking()
            .Where(a => a.Role == unappliedRole && a.ProviderAccountId != null);

        if (providerAccountId is { } accountId && accountId != Guid.Empty)
        {
            txQuery = txQuery.Where(t => t.ProviderAccountId == accountId);
            casesQuery = casesQuery.Where(c => c.ProviderAccountId == accountId);
            accountsQuery = accountsQuery.Where(a => a.ProviderAccountId == accountId);
        }

        var movements = await txQuery
            .OrderBy(t => t.OccurredAt)
            .Select(t => new UnappliedMovementSnapshot(
                t.Id,
                t.ProviderAccountId,
                t.ExternalTransactionId,
                t.Amount,
                t.Currency,
                t.OccurredAt,
                t.LedgerEntries.Any(e => e.Type == applyUnappliedType || e.Type == returnUnappliedType),
                t.LedgerEntries
                    .SelectMany(e => e.LedgerLines)
                    .Where(l => l.Account.Role == unappliedRole)
                    .Sum(l => l.Direction == "Credit" ? l.Amount : -l.Amount)))
            .ToListAsync(cancellationToken);

        var openCases = await casesQuery
            .OrderBy(c => c.CreatedAt)
            .Select(c => new UnappliedReviewCaseSnapshot(
                c.Id,
                c.ProviderAccountId,
                c.Status,
                c.Amount,
                c.Currency,
                c.CreatedAt))
            .ToListAsync(cancellationToken);

        var accountBalances = await accountsQuery
            .OrderBy(a => a.ProviderAccountId)
            .ThenBy(a => a.Currency)
            .Select(a => new UnappliedAccountBalanceSnapshot(
                a.Id,
                a.ProviderAccountId!.Value,
                a.Currency,
                a.LedgerLines.Sum(l => l.Direction == "Credit" ? l.Amount : -l.Amount)))
            .ToListAsync(cancellationToken);

        return new UnappliedReceiptsSnapshot(movements, openCases, accountBalances);
    }

    public async Task<IReadOnlyList<AcademyPayableBalanceSnapshot>> ListAcademyPayableBalancesAsync(
        Guid? providerAccountId,
        CancellationToken cancellationToken)
    {
        var payableRole = nameof(LedgerAccountRole.AcademyPayable);

        var query = context.LedgerAccounts.AsNoTracking()
            .Where(a => a.Role == payableRole);

        if (providerAccountId is { } accountId && accountId != Guid.Empty)
            query = query.Where(a => a.ProviderAccountId == accountId);

        return await query
            .OrderBy(a => a.ProviderAccountId)
            .ThenBy(a => a.TenantId)
            .ThenBy(a => a.Currency)
            .Select(a => new AcademyPayableBalanceSnapshot(
                a.Id,
                a.TenantId,
                a.ProviderAccountId,
                a.Currency,
                a.LedgerLines.Sum(l => l.Direction == "Credit" ? l.Amount : -l.Amount)))
            .ToListAsync(cancellationToken);
    }

    public async Task<ReconciliationSummaryDto> GetSummaryAsync(
        Guid? providerAccountId,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        var normalizedNow = PaymentTimestamps.NormalizeUtc(utcNow);

        var runsQuery = context.ReconciliationRuns.AsNoTracking();
        var findingsQuery = context.ReconciliationFindings.AsNoTracking()
            .Where(f => f.ResolvedAt == null);

        if (providerAccountId is { } accountId && accountId != Guid.Empty)
        {
            runsQuery = runsQuery.Where(r => r.ProviderAccountId == accountId);
            findingsQuery = findingsQuery.Where(f =>
                f.Run.ProviderAccountId == accountId || f.AggregateId == accountId);
        }

        var runs = await runsQuery
            .Select(r => new
            {
                r.Id,
                r.Kind,
                r.ProviderAccountId,
                ProviderName = r.ProviderAccount != null ? r.ProviderAccount.ProviderName : null,
                r.Status,
                r.StartedAt,
                r.FinishedAt,
                r.Counts
            })
            .ToListAsync(cancellationToken);

        var latestByGroup = runs
            .GroupBy(r => (r.Kind, r.ProviderAccountId))
            .Select(g => g
                .OrderByDescending(r => r.FinishedAt ?? r.StartedAt)
                .ThenByDescending(r => r.Id)
                .First())
            .OrderBy(r => r.Kind)
            .ThenBy(r => r.ProviderAccountId)
            .ToList();

        var latestSyncedUntilByGroup = runs
            .Where(r => r.Status == nameof(ReconciliationRunStatus.Completed) && r.Counts != null)
            .GroupBy(r => (r.Kind, r.ProviderAccountId))
            .ToDictionary(
                g => g.Key,
                g => g
                    .Select(r => (Timestamp: r.FinishedAt ?? r.StartedAt, Has: TryExtractSyncedUntil(r.Counts, out var su), SyncedUntil: su))
                    .Where(x => x.Has)
                    .OrderByDescending(x => x.Timestamp)
                    .Select(x => (DateTime?)x.SyncedUntil)
                    .FirstOrDefault());

        var kindSummaries = new List<ReconciliationKindSummaryDto>(latestByGroup.Count);
        var seenKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var run in latestByGroup)
        {
            seenKinds.Add(run.Kind);
            var referenceTime = PaymentTimestamps.NormalizeUtc(run.FinishedAt ?? run.StartedAt);
            var ageSeconds = Math.Max(0d, (normalizedNow - referenceTime).TotalSeconds);
            latestSyncedUntilByGroup.TryGetValue((run.Kind, run.ProviderAccountId), out var syncedUntilUtc);

            kindSummaries.Add(new ReconciliationKindSummaryDto(
                run.Kind,
                run.ProviderAccountId,
                run.ProviderName,
                run.Id,
                run.Status,
                PaymentTimestamps.NormalizeUtc(run.StartedAt),
                run.FinishedAt is { } fin ? PaymentTimestamps.NormalizeUtc(fin) : null,
                ageSeconds,
                syncedUntilUtc));
        }

        // Ensure every defined ReconciliationRunKind is represented in the summary dashboard.
        foreach (var kind in Enum.GetNames<ReconciliationRunKind>())
        {
            if (seenKinds.Contains(kind))
                continue;

            kindSummaries.Add(new ReconciliationKindSummaryDto(
                kind,
                providerAccountId,
                ProviderName: null,
                LastRunId: null,
                LastRunStatus: null,
                LastRunStartedAt: null,
                LastRunFinishedAt: null,
                LastRunAgeSeconds: null,
                SyncedUntilUtc: null));
        }

        var openFindings = await findingsQuery
            .Select(f => new { f.Severity, f.Kind })
            .ToListAsync(cancellationToken);

        var bySeverity = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            [nameof(ReconciliationFindingSeverity.Info)] = 0,
            [nameof(ReconciliationFindingSeverity.Warning)] = 0,
            [nameof(ReconciliationFindingSeverity.Critical)] = 0
        };
        var byKind = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var finding in openFindings)
        {
            bySeverity[finding.Severity] = bySeverity.GetValueOrDefault(finding.Severity) + 1;
            byKind[finding.Kind] = byKind.GetValueOrDefault(finding.Kind) + 1;
        }

        return new ReconciliationSummaryDto(
            normalizedNow,
            providerAccountId,
            kindSummaries.OrderBy(k => k.Kind).ThenBy(k => k.ProviderAccountId).ToArray(),
            openFindings.Count,
            bySeverity,
            byKind);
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
}
