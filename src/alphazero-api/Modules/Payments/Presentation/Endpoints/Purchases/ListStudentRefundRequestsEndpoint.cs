using AlphaZero.Modules.Payments.Application.Aftercare;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using ProblemDetails = Microsoft.AspNetCore.Mvc.ProblemDetails;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Purchases;

public sealed record ListStudentRefundRequestsRequest
{
    public string? Status { get; init; }
    public int Limit { get; init; } = 50;
}

public sealed class ListStudentRefundRequestsEndpointSummary : Summary<ListStudentRefundRequestsEndpoint>
{
    public ListStudentRefundRequestsEndpointSummary()
    {
        Summary = "List authenticated student's refund requests";
        Description = "Returns refund requests submitted by the authenticated student in the current tenant.";
        Response<IReadOnlyList<RefundRequestItem>>(StatusCodes.Status200OK, "Student refund requests.");
        Response<ProblemDetails>(StatusCodes.Status400BadRequest, "Invalid filter or limit.");
        Response<ProblemDetails>(StatusCodes.Status401Unauthorized, "Authentication or tenant context missing.");
    }
}

public sealed class ListStudentRefundRequestsEndpoint(PaymentsModule module, ITenantProvider tenantProvider)
    : Endpoint<ListStudentRefundRequestsRequest, IReadOnlyList<RefundRequestItem>>
{
    public override void Configure()
    {
        Get("/payments/refund-requests/me");
        Description(d => d.WithTags("Payments - Purchases"));
        Summary(new ListStudentRefundRequestsEndpointSummary());
    }

    public override async Task HandleAsync(ListStudentRefundRequestsRequest req, CancellationToken ct)
    {
        var context = PaymentsEndpointContext.ResolveStudentAndTenant(User, tenantProvider);
        if (context.IsError)
        {
            await this.SendErrorResponseAsync(context.Errors, ct);
            return;
        }

        var (tenantId, studentId) = context.Value;
        var result = await module.Send(new ListStudentRefundRequests(tenantId, studentId, req.Status, req.Limit), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
