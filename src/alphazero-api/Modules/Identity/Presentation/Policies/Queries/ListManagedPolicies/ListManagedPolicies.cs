using AlphaZero.Modules.Identity.Application.Policies.Queries.ListManagedPolicies;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Policies.Queries.ListManagedPolicies;

public class ListManagedPoliciesSummary : Summary<ListManagedPoliciesEndpoint>
{
    public ListManagedPoliciesSummary()
    {
        Summary = "Lists managed policies";
        Description = "Returns TenantAssignable managed policies for tenant-scoped callers and all managed policies (including Platform) for platform callers.";
        Response<IReadOnlyList<ManagedPolicyDto>>(200, "Managed policies retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing identity:ManagePrincipals or identity:ManagePolicies permission)");
    }
}

public class ListManagedPoliciesEndpoint : EndpointWithoutRequest<IReadOnlyList<ManagedPolicyDto>>
{
    private readonly IdentityModule _module;

    public ListManagedPoliciesEndpoint(IdentityModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Get("/identity/policies/managed");
        this.AccessControlAny((_, tenantId) =>
            tenantId.HasValue && tenantId.Value != Guid.Empty
                ? [
                    new PermissionRequirement(AlphaZero.Shared.Authorization.Permissions.Identity.ManagePrincipals.Name, ResourceArn.ForTenant(tenantId.Value)),
                    new PermissionRequirement(AlphaZero.Shared.Authorization.Permissions.Identity.ManagePolicies.Name, ResourceArn.AppUrn)
                  ]
                : [
                    new PermissionRequirement(AlphaZero.Shared.Authorization.Permissions.Identity.ManagePolicies.Name, ResourceArn.AppUrn)
                  ]);
        Description(d => d.WithTags("Identity Policies"));
        Summary(new ListManagedPoliciesSummary());
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var result = await _module.Send(new ListManagedPoliciesQuery(), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
