using AlphaZero.Modules.Library.Application.AccessCodes.Queries;
using AlphaZero.Modules.Library.Application.AccessCodes.Queries.GetLibraryAccessCodes;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Library.Presentation.Endpoints.AccessCodes.GetLibraryAccessCodes;

public record GetLibraryAccessCodesRequest(
    Guid LibraryId,
    string? Status,
    Guid? BatchId,
    int Page = 1,
    int PerPage = 25);

public class GetLibraryAccessCodesRequestValidator : Validator<GetLibraryAccessCodesRequest>
{
    public GetLibraryAccessCodesRequestValidator()
    {
        RuleFor(x => x.LibraryId).NotEmpty().WithMessage("LibraryId is required.");

        RuleFor(x => x.BatchId)
            .Must(id => !id.HasValue || id.Value != Guid.Empty)
            .WithMessage("BatchId cannot be an empty GUID.");

        RuleFor(x => x.Status)
            .Must(s => AccessCodeStatusParser.TryParse(s, out _))
            .WithMessage("Status must be one of: Minted, Distributed, Sold, Redeemed, Voided, Expired.");

        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PerPage).InclusiveBetween(1, 100);
    }
}

public class GetLibraryAccessCodesSummary : Summary<GetLibraryAccessCodesEndpoint>
{
    public GetLibraryAccessCodesSummary()
    {
        Summary = "Lists access codes for a library";
        Description = "Returns paginated hashed-only access code summaries for a specific library (never exposes plaintext or code hashes).";
        Response<PagedResult<AccessCodeSummaryDto>>(200, "Access code summaries retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing library:Audit permission on library)");
    }
}

public class GetLibraryAccessCodesEndpoint(LibraryModule module)
    : Endpoint<GetLibraryAccessCodesRequest, PagedResult<AccessCodeSummaryDto>>
{
    public override void Configure()
    {
        Get("/library/libraries/{LibraryId}/access-codes");
        this.AccessControl("library:Audit", (req, tenantId) => ResourceArn.ForLibrary(tenantId, req.LibraryId));
        Description(d => d.WithTags("Library"));
        Summary(new GetLibraryAccessCodesSummary());
    }

    public override async Task HandleAsync(GetLibraryAccessCodesRequest req, CancellationToken ct)
    {
        var query = new GetLibraryAccessCodesQuery(
            req.LibraryId,
            req.Status,
            req.BatchId,
            req.Page,
            req.PerPage);

        var result = await module.Send(query, ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
