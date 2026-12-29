using System.Reflection;
using System.Text.RegularExpressions;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Shared.Authorization;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
public sealed class HubAccessControlAttribute(string action, string service, string resourceTemplate) : Attribute
{
    public string Action { get; } = action;
    public string Service { get; } = service;
    public string ResourceTemplate { get; } = resourceTemplate;
}

public sealed partial class SignalRAccessControlFilter : IHubFilter
{
    [GeneratedRegex(@"\{(?<name>[^{}/]+)\}")]
    private static partial Regex PlaceholderRegex();

    public async ValueTask<object?> InvokeMethodAsync(
        HubInvocationContext invocationContext,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var attributes = invocationContext.HubMethod
            .GetCustomAttributes<HubAccessControlAttribute>(inherit: true)
            .ToArray();

        if (attributes.Length == 0)
        {
            return await next(invocationContext);
        }

        var services = invocationContext.Context.GetHttpContext()?.RequestServices
            ?? invocationContext.ServiceProvider;

        var authProvider = services.GetRequiredService<IAuthorizationContextProvider>();
        var tenantProvider = services.GetRequiredService<ITenantProvider>();
        var policyEvaluator = services.GetRequiredService<IPolicyEvaluatorService>();

        var authResult = authProvider.Get(invocationContext.Context.ConnectionAborted);
        if (authResult.IsError || authResult.Value is null)
        {
            throw new HubException("Unauthorized: authentication is required.");
        }

        var authContext = authResult.Value;
        var tenantId = authContext.TenantId ?? tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
        {
            throw new HubException("Forbidden: tenant context is missing.");
        }

        var parameters = invocationContext.HubMethod.GetParameters();
        var arguments = invocationContext.HubMethodArguments;

        foreach (var attribute in attributes)
        {
            var resolvedPath = ResolveResourceTemplate(attribute.ResourceTemplate, parameters, arguments);
            var arnResult = ResourceArn.Create(attribute.Service, tenantId.Value.ToString(), resolvedPath);
            if (arnResult.IsError)
            {
                throw new HubException("Invalid resource identifier.");
            }

            var targetContext = authContext.ForResource(attribute.Action, arnResult.Value);
            var decision = await policyEvaluator.Authorize(targetContext);
            if (decision.IsError)
            {
                throw new HubException($"Forbidden: missing {attribute.Action} permission.");
            }
        }

        return await next(invocationContext);
    }

    private static string ResolveResourceTemplate(
        string template,
        ParameterInfo[] parameters,
        IReadOnlyList<object?> arguments)
    {
        return PlaceholderRegex().Replace(template, match =>
        {
            var paramName = match.Groups["name"].Value;
            var index = Array.FindIndex(parameters, p =>
                string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase));

            if (index < 0 || index >= arguments.Count)
            {
                throw new HubException("Invalid resource identifier.");
            }

            var rawValue = arguments[index]?.ToString();
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                throw new HubException("Invalid resource identifier.");
            }

            if (paramName.EndsWith("Id", StringComparison.OrdinalIgnoreCase))
            {
                if (!Guid.TryParse(rawValue, out var parsedId) || parsedId == Guid.Empty)
                {
                    throw new HubException("Invalid resource identifier.");
                }

                return parsedId.ToString();
            }

            return rawValue;
        });
    }
}
