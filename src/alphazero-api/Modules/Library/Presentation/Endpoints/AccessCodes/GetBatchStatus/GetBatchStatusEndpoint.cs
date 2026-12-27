using AlphaZero.Modules.Library.Application.AccessCodes.Queries;
using AlphaZero.Modules.Library.Application.AccessCodes.Queries.GetBatchStatus;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Library.Presentation.Endpoints.AccessCodes.GetBatchStatus;

public record GetBatchStatusRequest(Guid BatchId);

public class GetBatchStatusRequestValidator : Validator<GetBatchStatusRequest>
{
    public GetBatchStatusRequestValidator()
    {
        RuleFor(x => x.BatchId).NotEmpty().WithMessage("BatchId is required.");
    }
}

public class GetBatchStatusSummary : Summary<GetBatchStatusEndpoint>
{
    public GetBatchStatusSummary()
    {
        Summary = "Gets status counts for an access code batch";
        Description = "Returns aggregated lifecycle status counts for a batch. Re-evaluates library:Audit against the owning library (or tenant for unassigned batches).";
        Response<BatchStatusDto>(200, "Batch status retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing library:Audit permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Batch not found (Batch.NotFound)");
    }
}

public class GetBatchStatusEndpoint(LibraryModule module)
    : Endpoint<GetBatchStatusRequest, BatchStatusDto>
{
    public override void Configure()
    {
        Get("/library/access-codes/batches/{BatchId}");
        this.AccessControl("library:Audit", (_, tenantId) => ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Library"));
        Summary(new GetBatchStatusSummary());
    }

    public override async Task HandleAsync(GetBatchStatusRequest req, CancellationToken ct)
    {
        var result = await module.Send(new GetBatchStatusQuery(req.BatchId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
