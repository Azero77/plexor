using AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalById;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Identity.Presentation.Principals.Queries.GetPrincipalById;

public record GetPrincipalByIdRequest
{
    public Guid PrincipalId { get; init; }
}

public class GetPrincipalByIdSummary : Summary<GetPrincipalByIdEndpoint>
{
    public GetPrincipalByIdSummary()
    {
        Summary = "Gets a principal by ID";
        Description = "Retrieves details for an IAM principal, including soft-delete status.";
        Response<PrincipalDetailsDto>(200, "Principal retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing identity:ManagePrincipals permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Principal not found (Principal.NotFound)");
    }
}

public class GetPrincipalByIdEndpoint : Endpoint<GetPrincipalByIdRequest, PrincipalDetailsDto>
{
    private readonly IdentityModule _module;

    public GetPrincipalByIdEndpoint(IdentityModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Get("/identity/principals/{PrincipalId}");
        this.AccessControl("identity:ManagePrincipals", (req, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Identity"));
        Summary(new GetPrincipalByIdSummary());
    }

    public override async Task HandleAsync(GetPrincipalByIdRequest req, CancellationToken ct)
    {
        var query = new GetPrincipalByIdQuery(req.PrincipalId);
        var result = await _module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
