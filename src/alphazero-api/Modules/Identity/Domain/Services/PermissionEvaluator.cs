using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Identity.Domain.Services;

public sealed record PermissionEvaluationRequest(
    string Permission,
    ResourcePattern? CallerScope,
    Guid? CallerTenantId,
    ResourcePattern? TargetScope = null,
    IReadOnlyCollection<ResourcePattern>? TargetResources = null,
    bool IsPlatformPolicy = false);

public interface IPermissionEvaluator
{
    string Permission { get; }
    ErrorOr<Success> Evaluate(PermissionEvaluationRequest request);
}

public interface IPermissionEvaluatorResolver
{
    IPermissionEvaluator? Resolve(string permission);
    ErrorOr<Success> EvaluateIfRegistered(PermissionEvaluationRequest request);
}

public sealed class PermissionEvaluatorResolver : IPermissionEvaluatorResolver
{
    private readonly IReadOnlyDictionary<string, IPermissionEvaluator> _evaluators;

    public PermissionEvaluatorResolver(IEnumerable<IPermissionEvaluator> evaluators)
    {
        _evaluators = evaluators.ToDictionary(
            e => e.Permission,
            e => e,
            StringComparer.OrdinalIgnoreCase);
    }

    public IPermissionEvaluator? Resolve(string permission) =>
        _evaluators.TryGetValue(permission, out var evaluator) ? evaluator : null;

    public ErrorOr<Success> EvaluateIfRegistered(PermissionEvaluationRequest request)
    {
        var evaluator = Resolve(request.Permission);
        return evaluator is null ? Result.Success : evaluator.Evaluate(request);
    }
}

public sealed class ManagePrincipalsPermissionEvaluator : IPermissionEvaluator
{
    public string Permission => Permissions.Identity.ManagePrincipals.Name;

    public ErrorOr<Success> Evaluate(PermissionEvaluationRequest request)
    {
        if (request.CallerScope is null)
            return Error.Forbidden("Identity.Scope.Required", "Caller principal scope is required.");

        var callerScope = request.CallerScope;

        if (request.IsPlatformPolicy && !IsPlatformScope(callerScope))
            return Error.Forbidden("Identity.Policy.PlatformNotAllowed", "Tenant-scoped callers cannot assign platform policies.");

        if (request.TargetScope is not null && !IsScopeContainedIn(callerScope, request.TargetScope))
        {
            return Error.Forbidden(
                "Identity.Scope.Exceeded",
                $"Target scope '{request.TargetScope.Value}' exceeds caller scope '{callerScope.Value}'.");
        }

        if (request.TargetResources is not null)
        {
            foreach (var targetResource in request.TargetResources)
            {
                if (!IsScopeContainedIn(callerScope, targetResource))
                {
                    return Error.Forbidden(
                        "Identity.Scope.Exceeded",
                        $"Target resource '{targetResource.Value}' exceeds caller scope '{callerScope.Value}'.");
                }
            }
        }

        return Result.Success;
    }

    private static bool IsPlatformScope(ResourcePattern scope) =>
        scope.TenantIdString == "*" ||
        string.Equals(scope.TenantIdString, ResourceArn.GlobalTenant, StringComparison.OrdinalIgnoreCase);

    public static bool IsScopeContainedIn(ResourcePattern callerScope, ResourcePattern targetScope)
    {
        if (callerScope.Value == ResourcePattern.All.Value)
            return true;

        // Service segment
        if (callerScope.Service != "*" &&
            (targetScope.Service == "*" || !string.Equals(callerScope.Service, targetScope.Service, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        // TenantId segment
        if (callerScope.TenantIdString != "*")
        {
            if (targetScope.TenantIdString == "*")
                return false;

            if (string.Equals(targetScope.TenantIdString, ResourceArn.GlobalTenant, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(callerScope.TenantIdString, ResourceArn.GlobalTenant, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!string.Equals(callerScope.TenantIdString, targetScope.TenantIdString, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        // ResourcePath segment
        var callerPath = callerScope.ResourcePath;
        var targetPath = targetScope.ResourcePath;

        if (callerPath == "*")
            return true;

        if (targetPath == "*")
            return false;

        if (callerPath.EndsWith('*'))
        {
            var callerPrefix = callerPath.TrimEnd('*', '/');
            var targetNormalized = targetPath.EndsWith('*') ? targetPath.TrimEnd('*', '/') : targetPath;

            return string.Equals(targetNormalized, callerPrefix, StringComparison.OrdinalIgnoreCase) ||
                   targetNormalized.StartsWith(callerPrefix + "/", StringComparison.OrdinalIgnoreCase);
        }

        if (targetPath.EndsWith('*'))
            return false;

        return string.Equals(callerPath, targetPath, StringComparison.OrdinalIgnoreCase);
    }
}
