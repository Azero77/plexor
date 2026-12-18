using AlphaZero.Modules.Payments.Domain.Reconciliation;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Payments.Application.Reconciliation;

public sealed record ListReconciliationRuns(
    Guid? ProviderAccountId = null,
    string? Kind = null,
    int Page = 1,
    int PageSize = 25) : IQuery<ReconciliationRunPage>;

public sealed class ListReconciliationRunsHandler(IReconciliationStore store)
    : IRequestHandler<ListReconciliationRuns, ErrorOr<ReconciliationRunPage>>
{
    public async Task<ErrorOr<ReconciliationRunPage>> Handle(
        ListReconciliationRuns request,
        CancellationToken cancellationToken)
    {
        ReconciliationRunKind? parsedKind = null;
        if (!string.IsNullOrWhiteSpace(request.Kind))
        {
            if (!Enum.TryParse<ReconciliationRunKind>(request.Kind.Trim(), ignoreCase: true, out var kind))
                return Error.Validation("Reconciliation.Kind", "Unsupported reconciliation run kind.");
            parsedKind = kind;
        }

        return await store.ListRunsAsync(
            request.ProviderAccountId,
            parsedKind,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}

public sealed record ListReconciliationFindings(
    Guid? RunId = null,
    Guid? ProviderAccountId = null,
    string? Severity = null,
    bool? UnresolvedOnly = null,
    int Page = 1,
    int PageSize = 25) : IQuery<ReconciliationFindingPage>;

public sealed class ListReconciliationFindingsHandler(IReconciliationStore store)
    : IRequestHandler<ListReconciliationFindings, ErrorOr<ReconciliationFindingPage>>
{
    public async Task<ErrorOr<ReconciliationFindingPage>> Handle(
        ListReconciliationFindings request,
        CancellationToken cancellationToken)
    {
        ReconciliationFindingSeverity? parsedSeverity = null;
        if (!string.IsNullOrWhiteSpace(request.Severity))
        {
            if (!Enum.TryParse<ReconciliationFindingSeverity>(request.Severity.Trim(), ignoreCase: true, out var severity))
                return Error.Validation("Reconciliation.Severity", "Unsupported finding severity.");
            parsedSeverity = severity;
        }

        return await store.ListFindingsAsync(
            request.RunId,
            request.ProviderAccountId,
            parsedSeverity,
            request.UnresolvedOnly,
            request.Page,
            request.PageSize,
            cancellationToken);
    }
}
