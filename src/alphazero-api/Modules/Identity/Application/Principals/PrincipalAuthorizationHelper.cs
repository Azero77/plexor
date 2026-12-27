using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Identity.Application.Principals;

internal static class PrincipalAuthorizationHelper
{
    public static ResourcePattern? GetCallerScope(
        IAuthorizationContextProvider authorizationContextProvider,
        CancellationToken cancellationToken)
    {
        var authContextResult = authorizationContextProvider.Get(cancellationToken);
        if (authContextResult.IsError ||
            authContextResult.Value is not PrincipalUserAuthorizationContext principalContext ||
            string.IsNullOrWhiteSpace(principalContext.PrincipalScope))
        {
            return null;
        }

        var scopeResult = ResourcePattern.Create(principalContext.PrincipalScope);
        return scopeResult.IsError ? null : scopeResult.Value;
    }

    public static bool IsPlatformCaller(ResourcePattern? callerScope) =>
        callerScope is not null && ManagePrincipalsPermissionEvaluator.IsPlatformScope(callerScope);
}
