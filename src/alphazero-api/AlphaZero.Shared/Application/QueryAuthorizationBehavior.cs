using System.Reflection;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Shared.Application;

public enum NotFoundPolicy
{
    MaskAsForbidden,
    MaskAsNotFound,
    PassThroughNotFound
}

public interface IQueryAuthorizer<in TRequest, in TResponse>
{
    bool AllowAnonymous => false;
    NotFoundPolicy NotFoundPolicy => NotFoundPolicy.MaskAsForbidden;
    (string Permission, ResourceArn Resource)? GetPreReadRequirement(TRequest request, AuthorizationContext context) => null;
    Guid? GetResourceTenantId(TResponse response) => null;
    (string Permission, ResourceArn Resource)? GetPostReadStaffRequirement(TResponse response, AuthorizationContext context) => null;
    bool CanAccessLoadedResource(TRequest request, TResponse response, AuthorizationContext context) => false;
}

public sealed class QueryAuthorizationBehavior<TRequest, TResponse>(
    IEnumerable<IQueryAuthorizer<TRequest, TResponse>> authorizers,
    IAuthorizationContextProvider authorizationContextProvider,
    IPolicyEvaluatorService policyEvaluator)
    : IPipelineBehavior<TRequest, ErrorOr<TResponse>>
    where TRequest : IRequest<ErrorOr<TResponse>>
{
    public async Task<ErrorOr<TResponse>> Handle(
        TRequest request,
        RequestHandlerDelegate<ErrorOr<TResponse>> next,
        CancellationToken cancellationToken)
    {
        var authorizer = authorizers.FirstOrDefault();
        if (authorizer is null)
            return await next(cancellationToken);

        var authResult = authorizationContextProvider.Get(cancellationToken);
        if (authResult.IsError)
            return authResult.Errors;

        var context = authResult.Value;
        var isAuthenticated = context is not null && !string.IsNullOrWhiteSpace(context.AuthenticationMethod);
        if (!isAuthenticated && !authorizer.AllowAnonymous)
            return Error.Unauthorized("Auth.Unauthenticated", "Authentication is required.");

        if (isAuthenticated)
        {
            var preRequirement = authorizer.GetPreReadRequirement(request, context!);
            if (preRequirement is not null)
            {
                var decision = await policyEvaluator.Authorize(
                    context!.ForResource(preRequirement.Value.Permission, preRequirement.Value.Resource));
                if (!decision.IsError)
                    return await next(cancellationToken);
            }
        }

        var result = await next(cancellationToken);
        if (result.IsError)
        {
            if (result.Errors.Any(e => e.Type == ErrorType.NotFound)
                && authorizer.NotFoundPolicy != NotFoundPolicy.PassThroughNotFound)
            {
                return Deny(authorizer.NotFoundPolicy);
            }

            return result.Errors;
        }

        if (isAuthenticated)
        {
            var resourceTenantId = authorizer.GetResourceTenantId(result.Value);
            if (resourceTenantId.HasValue && context!.TenantId.HasValue && resourceTenantId.Value != context.TenantId.Value)
                return Deny(authorizer.NotFoundPolicy);

            var postRequirement = authorizer.GetPostReadStaffRequirement(result.Value, context!);
            if (postRequirement is not null)
            {
                var decision = await policyEvaluator.Authorize(
                    context!.ForResource(postRequirement.Value.Permission, postRequirement.Value.Resource));
                if (!decision.IsError)
                    return result;
            }
        }

        if (authorizer.CanAccessLoadedResource(request, result.Value, context!))
            return result;

        return Deny(authorizer.NotFoundPolicy);
    }

    private static Error Deny(NotFoundPolicy policy) => policy == NotFoundPolicy.MaskAsNotFound
        ? Error.NotFound("Access.NotFound", "Resource not found.")
        : Error.Forbidden("Access.Denied", "Access denied.");
}

public static class QueryAuthorizationExtensions
{
    public static void AddQueryAuthorizersFromAssembly(this IServiceCollection services, Assembly assembly)
    {
        services.Scan(scan => scan.FromAssemblies(assembly)
            .AddClasses(classes => classes.AssignableTo(typeof(IQueryAuthorizer<,>)))
            .AsImplementedInterfaces()
            .WithScopedLifetime());
    }
}
