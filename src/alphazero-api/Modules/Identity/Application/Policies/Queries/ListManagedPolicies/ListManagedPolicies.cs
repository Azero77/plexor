using AlphaZero.Modules.Identity.Application.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Identity.Application.Policies.Queries.ListManagedPolicies;

public record ManagedPolicyDto(
    Guid Id,
    string Name,
    ManagedPolicyClassification Classification,
    List<ManagedPolicyStatement> Statements);

public record ListManagedPoliciesQuery() : IRequest<ErrorOr<IReadOnlyList<ManagedPolicyDto>>>;

public sealed class ListManagedPoliciesQueryHandler
    : IRequestHandler<ListManagedPoliciesQuery, ErrorOr<IReadOnlyList<ManagedPolicyDto>>>
{
    private readonly IManagedPolicyRepository _managedPolicyRepository;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;

    public ListManagedPoliciesQueryHandler(
        IManagedPolicyRepository managedPolicyRepository,
        IAuthorizationContextProvider authorizationContextProvider)
    {
        _managedPolicyRepository = managedPolicyRepository;
        _authorizationContextProvider = authorizationContextProvider;
    }

    public async Task<ErrorOr<IReadOnlyList<ManagedPolicyDto>>> Handle(
        ListManagedPoliciesQuery request,
        CancellationToken cancellationToken)
    {
        var callerScope = PrincipalAuthorizationHelper.GetCallerScope(_authorizationContextProvider, cancellationToken);
        var isPlatformCaller = PrincipalAuthorizationHelper.IsPlatformCaller(callerScope);

        var policies = isPlatformCaller
            ? await _managedPolicyRepository.GetAll(cancellationToken)
            : await _managedPolicyRepository.Get(
                p => p.Classification == ManagedPolicyClassification.TenantAssignable,
                cancellationToken);

        return policies
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => new ManagedPolicyDto(p.Id, p.Name, p.Classification, p.Statements))
            .ToList();
    }
}
