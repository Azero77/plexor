using System.Text.Json;
using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Reconciliation;

public interface ICourseCatalogSnapshotProvider
{
    Task<ErrorOr<IReadOnlyList<SourceCoursePlanSnapshot>>> GetCoursePlanSnapshotsAsync(
        IReadOnlyCollection<Guid>? tenantIds,
        IReadOnlyCollection<Guid>? coursePlanIds,
        CancellationToken cancellationToken);
}

public sealed record NonProviderReconciliationThresholds(
    TimeSpan StaleSessionSla,
    TimeSpan StaleSessionMissingExternalIdGrace,
    TimeSpan UnappliedAgingThreshold)
{
    public static NonProviderReconciliationThresholds Default { get; } = new(
        StaleSessionSla: TimeSpan.FromHours(24),
        StaleSessionMissingExternalIdGrace: TimeSpan.FromMinutes(15),
        UnappliedAgingThreshold: TimeSpan.FromHours(48));
}

public interface INonProviderReconciliationStore
{
    Task<LedgerInternalSnapshot> LoadLedgerInternalSnapshotAsync(
        Guid? providerAccountId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<MirrorProductSnapshot>> ListProductMirrorsAsync(
        Guid? tenantId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<PendingSessionSnapshot>> ListPendingCheckoutSessionsAsync(
        Guid? providerAccountId,
        DateTime createdBeforeUtc,
        CancellationToken cancellationToken);

    Task<UnappliedReceiptsSnapshot> LoadUnappliedReceiptsSnapshotAsync(
        Guid? providerAccountId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<AcademyPayableBalanceSnapshot>> ListAcademyPayableBalancesAsync(
        Guid? providerAccountId,
        CancellationToken cancellationToken);

    Task<ReconciliationSummaryDto> GetSummaryAsync(
        Guid? providerAccountId,
        DateTime utcNow,
        CancellationToken cancellationToken);
}

public sealed record LedgerInternalSnapshot(
    IReadOnlyList<LedgerEntrySnapshot> Entries,
    IReadOnlyList<ProviderTransactionLedgerSnapshot> Transactions,
    IReadOnlyList<LedgerLineSnapshot> OrphanLines);

public sealed record UnappliedReceiptsSnapshot(
    IReadOnlyList<UnappliedMovementSnapshot> Movements,
    IReadOnlyList<UnappliedReviewCaseSnapshot> OpenCases,
    IReadOnlyList<UnappliedAccountBalanceSnapshot> AccountBalances);

public sealed record ReconciliationKindSummaryDto(
    string Kind,
    Guid? ProviderAccountId,
    string? ProviderName,
    Guid? LastRunId,
    string? LastRunStatus,
    DateTime? LastRunStartedAt,
    DateTime? LastRunFinishedAt,
    double? LastRunAgeSeconds,
    DateTime? SyncedUntilUtc);

public sealed record ReconciliationSummaryDto(
    DateTime GeneratedAtUtc,
    Guid? ProviderAccountId,
    IReadOnlyList<ReconciliationKindSummaryDto> Kinds,
    int OpenFindingsTotal,
    IReadOnlyDictionary<string, int> OpenFindingsBySeverity,
    IReadOnlyDictionary<string, int> OpenFindingsByKind);

public sealed record RunNonProviderReconciliation(
    ReconciliationRunKind Kind,
    string TriggeredBy,
    Guid? ProviderAccountId = null,
    NonProviderReconciliationThresholds? Thresholds = null) : ICommand<ReconciliationRunDto>;

public sealed class RunNonProviderReconciliationHandler(
    INonProviderReconciliationStore nonProviderStore,
    ICourseCatalogSnapshotProvider courseCatalogProvider,
    ISender sender,
    IClock clock)
    : IRequestHandler<RunNonProviderReconciliation, ErrorOr<ReconciliationRunDto>>
{
    public async Task<ErrorOr<ReconciliationRunDto>> Handle(
        RunNonProviderReconciliation request,
        CancellationToken cancellationToken)
    {
        if (!NonProviderReconciliationEvaluator.IsNonProviderKind(request.Kind))
        {
            return Error.Validation(
                "Reconciliation.Kind",
                $"Reconciliation kind '{request.Kind}' is not a non-provider check.");
        }

        var thresholds = request.Thresholds ?? NonProviderReconciliationThresholds.Default;
        var utcNow = AlphaZero.Modules.Payments.Domain.PaymentTimestamps.NormalizeUtc(clock.Now);
        var runId = Guid.CreateVersion7();

        var started = await sender.Send(
            new StartReconciliationRun(runId, request.ProviderAccountId, request.Kind, request.TriggeredBy),
            cancellationToken);
        if (started.IsError)
            return started.Errors;

        IReadOnlyList<ReconciliationFindingCandidate> evaluated;
        int checkedCount;

        try
        {
            switch (request.Kind)
            {
                case ReconciliationRunKind.LedgerInternal:
                {
                    var snapshot = await nonProviderStore.LoadLedgerInternalSnapshotAsync(
                        request.ProviderAccountId,
                        cancellationToken);
                    evaluated = NonProviderReconciliationEvaluator.EvaluateLedgerInternal(
                        snapshot.Entries,
                        snapshot.Transactions,
                        snapshot.OrphanLines);
                    checkedCount = snapshot.Entries.Count + snapshot.Transactions.Count + snapshot.OrphanLines.Count;
                    break;
                }
                case ReconciliationRunKind.MirrorVsCourses:
                {
                    var mirrors = await nonProviderStore.ListProductMirrorsAsync(
                        tenantId: null,
                        cancellationToken);
                    var sourceResult = await courseCatalogProvider.GetCoursePlanSnapshotsAsync(
                        tenantIds: null,
                        coursePlanIds: null,
                        cancellationToken);
                    if (sourceResult.IsError)
                    {
                        var failureFindings = new[]
                        {
                            new NewReconciliationFinding(
                                ReconciliationFindingSeverity.Critical,
                                "MirrorSourceQueryFailed",
                                null,
                                string.Join("; ", sourceResult.Errors.Select(e => $"{e.Code}: {e.Description}")))
                        };
                        var failedCounts = JsonSerializer.Serialize(new
                        {
                            syncedUntil = utcNow.ToString("O"),
                            sourceQueryFailed = true,
                            mirrorsChecked = mirrors.Count,
                            findingsCount = failureFindings.Length
                        });
                        return await sender.Send(
                            new FinishReconciliationRun(
                                runId,
                                ReconciliationRunStatus.Failed,
                                failedCounts,
                                failureFindings),
                            cancellationToken);
                    }

                    evaluated = NonProviderReconciliationEvaluator.EvaluateMirrorVsCourses(
                        mirrors,
                        sourceResult.Value);
                    checkedCount = mirrors.Count + sourceResult.Value.Count;
                    break;
                }
                case ReconciliationRunKind.StaleSessions:
                {
                    var minThreshold = thresholds.StaleSessionMissingExternalIdGrace < thresholds.StaleSessionSla
                        ? thresholds.StaleSessionMissingExternalIdGrace
                        : thresholds.StaleSessionSla;
                    var cutoff = utcNow.Subtract(minThreshold);
                    var pendingSessions = await nonProviderStore.ListPendingCheckoutSessionsAsync(
                        request.ProviderAccountId,
                        cutoff,
                        cancellationToken);
                    evaluated = NonProviderReconciliationEvaluator.EvaluateStaleSessions(
                        pendingSessions,
                        utcNow,
                        thresholds.StaleSessionSla,
                        thresholds.StaleSessionMissingExternalIdGrace);
                    checkedCount = pendingSessions.Count;
                    break;
                }
                case ReconciliationRunKind.UnappliedReceipts:
                {
                    var snapshot = await nonProviderStore.LoadUnappliedReceiptsSnapshotAsync(
                        request.ProviderAccountId,
                        cancellationToken);
                    evaluated = NonProviderReconciliationEvaluator.EvaluateUnappliedReceipts(
                        snapshot.Movements,
                        snapshot.OpenCases,
                        snapshot.AccountBalances,
                        utcNow,
                        thresholds.UnappliedAgingThreshold);
                    checkedCount = snapshot.Movements.Count + snapshot.OpenCases.Count + snapshot.AccountBalances.Count;
                    break;
                }
                case ReconciliationRunKind.NegativePayables:
                {
                    var payables = await nonProviderStore.ListAcademyPayableBalancesAsync(
                        request.ProviderAccountId,
                        cancellationToken);
                    evaluated = NonProviderReconciliationEvaluator.EvaluateNegativePayables(payables);
                    checkedCount = payables.Count;
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException(nameof(request.Kind), request.Kind, "Unhandled reconciliation kind.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var failureFindings = new[]
            {
                new NewReconciliationFinding(
                    ReconciliationFindingSeverity.Critical,
                    "ReconciliationExecutionFailed",
                    request.ProviderAccountId,
                    ex.Message)
            };
            var failedCounts = JsonSerializer.Serialize(new
            {
                executionFailed = true,
                findingsCount = failureFindings.Length
            });
            return await sender.Send(
                new FinishReconciliationRun(
                    runId,
                    ReconciliationRunStatus.Failed,
                    failedCounts,
                    failureFindings),
                cancellationToken);
        }

        var findings = evaluated
            .Select(f => new NewReconciliationFinding(f.Severity, f.Kind, f.AggregateId, f.Detail))
            .ToArray();

        var countsJson = JsonSerializer.Serialize(new
        {
            syncedUntil = utcNow.ToString("O"),
            checkedCount,
            findingsCount = findings.Length,
            criticalCount = findings.Count(f => f.Severity == ReconciliationFindingSeverity.Critical),
            warningCount = findings.Count(f => f.Severity == ReconciliationFindingSeverity.Warning),
            infoCount = findings.Count(f => f.Severity == ReconciliationFindingSeverity.Info)
        });

        return await sender.Send(
            new FinishReconciliationRun(
                runId,
                ReconciliationRunStatus.Completed,
                countsJson,
                findings),
            cancellationToken);
    }
}

public sealed record GetReconciliationSummary(Guid? ProviderAccountId = null) : IQuery<ReconciliationSummaryDto>;

public sealed class GetReconciliationSummaryHandler(
    INonProviderReconciliationStore store,
    IClock clock)
    : IRequestHandler<GetReconciliationSummary, ErrorOr<ReconciliationSummaryDto>>
{
    public async Task<ErrorOr<ReconciliationSummaryDto>> Handle(
        GetReconciliationSummary request,
        CancellationToken cancellationToken)
    {
        var utcNow = AlphaZero.Modules.Payments.Domain.PaymentTimestamps.NormalizeUtc(clock.Now);
        return await store.GetSummaryAsync(request.ProviderAccountId, utcNow, cancellationToken);
    }
}
