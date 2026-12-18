using AlphaZero.Modules.Payments.Application.Finance;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Finance;

public sealed record GetReviewCaseRequest
{
    public Guid CaseId { get; init; }
    public Guid? TenantId { get; init; }
}

public sealed class GetReviewCaseEndpoint(PaymentsModule module)
    : Endpoint<GetReviewCaseRequest, PaymentReviewCaseDto>
{
    public override void Configure()
    {
        Get("/payments/review-cases/{caseId}");
        this.AccessControl(
            "payments:OpenReview",
            req => req.TenantId is { } t && t != Guid.Empty ? ResourceArn.ForTenant(t) : ResourceArn.AppUrn);
        Description(d => d.WithTags("Payments - Finance Review"));
    }

    public override async Task HandleAsync(GetReviewCaseRequest req, CancellationToken ct)
    {
        var scope = PaymentsEndpointContext.ResolveOptionalStaffTenantScope(User, req.TenantId);
        if (scope.IsError)
        {
            await this.SendErrorResponseAsync(scope.Errors, ct);
            return;
        }

        var result = await module.Send(new GetReviewCase(req.CaseId, scope.Value), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
