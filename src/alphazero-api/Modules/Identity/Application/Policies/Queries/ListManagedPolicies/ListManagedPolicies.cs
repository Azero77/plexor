using AlphaZero.Modules.Identity.Application.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Shared.Authorization;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Identity.Application.Policies.Queries.ListManagedPolicies;

public record ManagedPolicyDto(
    Guid Id,
    string Name,
    ManagedPolicyClassification Classification,
    List<ManagedPolicyStatement> Statements);

public interface IManagedPolicyQueryService
{
    Task<IReadOnlyList<ManagedPolicyDto>> ListAsync(
        bool includePlatform,
        CancellationToken cancellationToken = default);
}

public record ListManagedPoliciesQuery() : IRequest<ErrorOr<IReadOnlyList<ManagedPolicyDto>>>;

public sealed class ListManagedPoliciesQueryHandler
    : IRequestHandler<ListManagedPoliciesQuery, ErrorOr<IReadOnlyList<ManagedPolicyDto>>>
{
    private readonly IManagedPolicyQueryService _managedPolicyQueryService;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;

    public ListManagedPoliciesQueryHandler(
        IManagedPolicyQueryService managedPolicyQueryService,
        IAuthorizationContextProvider authorizationContextProvider)
    {
        _managedPolicyQueryService = managedPolicyQueryService;
        _authorizationContextProvider = authorizationContextProvider;
    }

    public async Task<ErrorOr<IReadOnlyList<ManagedPolicyDto>>> Handle(
        ListManagedPoliciesQuery request,
        CancellationToken cancellationToken)
    {
        var callerScope = PrincipalAuthorizationHelper.GetCallerScope(_authorizationContextProvider, cancellationToken);
        var isPlatformCaller = PrincipalAuthorizationHelper.IsPlatformCaller(callerScope);

        var policies = await _managedPolicyQueryService.ListAsync(isPlatformCaller, cancellationToken);
        return policies.ToList();
    }
}
