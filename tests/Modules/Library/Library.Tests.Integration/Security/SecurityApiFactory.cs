using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using Library.Tests.Integration.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Library.Tests.Integration.Security;

public class FakePersonaPolicyEvaluator(IHttpContextAccessor httpContextAccessor) : IPolicyEvaluatorService
{
    public Task<ErrorOr<Success>> Authorize(AuthorizationContext context)
    {
        var httpContext = httpContextAccessor.HttpContext;
        var persona = httpContext?.Request.Headers["X-Persona"].ToString();

        var allowedPermissions = persona switch
        {
            "Worker" => new[] { "library:SellCodes" },
            "Accountant" => new[] { "library:Audit", "library:AttachCourses" },
            "Manager" => new[] { "library:GenerateCodes", "library:SellCodes", "library:ManageInventory", "library:Audit" },
            "Admin" => new[] { "library:GenerateCodes", "library:SellCodes", "library:ManageInventory", "library:Audit" },
            _ => new[] { "library:GenerateCodes", "library:SellCodes", "library:ManageInventory", "library:Audit", "courses:Enroll", "library:AttachCourses" }
        };

        if (context.RequiredPermission != null && !allowedPermissions.Contains(context.RequiredPermission))
        {
            return Task.FromResult<ErrorOr<Success>>(
                Error.Forbidden("Access.Denied", $"Persona '{persona}' lacks permission '{context.RequiredPermission}'"));
        }

        // Library scoping for Manager and Worker personas:
        // A Manager/Worker may be scoped to their own library (passed via X-Scoped-Library-Id).
        // If the request targets a different library, or a Worker hits a non-library (tenant) ARN,
        // deny with 403 Forbidden.
        if (persona is "Manager" or "Worker" && httpContext?.Request.Headers.TryGetValue("X-Scoped-Library-Id", out var scopedLib) == true)
        {
            if (Guid.TryParse(scopedLib, out var scopedLibId))
            {
                var targetArn = ResourceArn.Create(context.ResourceType, context.TenantId?.ToString() ?? ResourceArn.GlobalTenant, context.ResourcePath);
                if (!targetArn.IsError)
                {
                    if (persona == "Worker" && !string.Equals(context.ResourceType, "library", StringComparison.OrdinalIgnoreCase))
                    {
                        return Task.FromResult<ErrorOr<Success>>(
                            Error.Forbidden("Access.Denied", "Worker is not authorized for tenant-scoped resources."));
                    }

                    if (string.Equals(context.ResourceType, "library", StringComparison.OrdinalIgnoreCase))
                    {
                        var targetLibId = targetArn.Value.ExtractResourceId();
                        if (targetLibId.HasValue && targetLibId.Value != scopedLibId)
                        {
                            return Task.FromResult<ErrorOr<Success>>(
                                Error.Forbidden("Access.Denied", $"{persona} is not authorized for this library."));
                        }
                    }
                }
            }
        }

        return Task.FromResult<ErrorOr<Success>>(Result.Success);
    }
}

public class SecurityApiFactory : ApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Testing:BypassIAM", "false");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPolicyEvaluatorService>();
            services.AddScoped<IPolicyEvaluatorService, FakePersonaPolicyEvaluator>();
        });
    }
}

[CollectionDefinition("LibrarySecurityIntegration")]
public class SecurityIntegrationCollection : ICollectionFixture<SecurityApiFactory> { }
