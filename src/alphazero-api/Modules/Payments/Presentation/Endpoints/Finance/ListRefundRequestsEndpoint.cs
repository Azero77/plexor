using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using ProblemDetails = Microsoft.AspNetCore.Mvc.ProblemDetails;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record ListRefundRequestsRequest
{
    public Guid? TenantId { get; init; }
    public Guid? PurchaseId { get; init; }
    public string? Status { get; init; }
    public int Limit { get; init; } = 50;
}

public sealed class ListRefundRequestsEndpointSummary : Summary<ListRefundRequestsEndpoint>
{
    public ListRefundRequestsEndpointSummary()
    {
        Summary = "List platform refund requests";
        Description = "Lists refund requests across tenants or scoped by tenant, purchase, and status for platform finance operators.";
        Response<IReadOnlyList<RefundRequestItem>>(StatusCodes.Status200OK, "Refund requests returned.");
        Response<ProblemDetails>(StatusCodes.Status400BadRequest, "Invalid filter or limit.");
        Response<ProblemDetails>(StatusCodes.Status401Unauthorized, "Missing or invalid authentication credentials.");
        Response<ProblemDetails>(StatusCodes.Status403Forbidden, "Missing payments:IssueRefund permission or invalid tenant scope.");
    }
}

public sealed class ListRefundRequestsEndpoint(PaymentsModule module)
    : Endpoint<ListRefundRequestsRequest, IReadOnlyList<RefundRequestItem>>
{
    public override void Configure()
    {
        Get("/payments/refund-requests");
        this.AccessControl("payments:IssueRefund", _ => ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Refunds"));
        Summary(new ListRefundRequestsEndpointSummary());
    }

    public override async Task HandleAsync(ListRefundRequestsRequest req, CancellationToken ct)
    {
        var scope = PaymentsEndpointContext.ResolveOptionalStaffTenantScope(User, req.TenantId);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var result = await module.Send(
            new ListPlatformRefundRequests(scope.Value, req.PurchaseId, req.Status, req.Limit), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
