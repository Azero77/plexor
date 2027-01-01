using AlphaZero.Modules.Library.Application.AccessCodes.Queries;
using AlphaZero.Modules.Library.Application.AccessCodes.Queries.SearchAccessCodes;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Library.Presentation.Endpoints.AccessCodes.SearchAccessCodes;

public record SearchAccessCodesRequest(
    Guid? LibraryId,
    string? RawCode,
    Guid? BatchId,
    string? Status,
    int Page = 1,
    int PerPage = 25);

public class SearchAccessCodesRequestValidator : Validator<SearchAccessCodesRequest>
{
    public SearchAccessCodesRequestValidator()
    {
        RuleFor(x => x.LibraryId)
            .Must(id => !id.HasValue || id.Value != Guid.Empty)
            .WithMessage("LibraryId cannot be an empty GUID.");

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

public class SearchAccessCodesSummary : Summary<SearchAccessCodesEndpoint>
{
    public SearchAccessCodesSummary()
    {
        Summary = "Searches access codes without exposing secrets";
        Description = "POS lookup obeying the hashed-only secret invariant. rawCode uses exact hash-normalized match only (never substring/LIKE search and never logged).";
        Response<PagedResult<AccessCodeSummaryDto>>(200, "Matching access code summaries (zero plaintext fields)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing library:SellCodes permission on requested library/tenant)");
    }
}

public class SearchAccessCodesEndpoint(LibraryModule module)
    : Endpoint<SearchAccessCodesRequest, PagedResult<AccessCodeSummaryDto>>
{
    public override void Configure()
    {
        Get("/library/access-codes/search");
        this.AccessControl("library:SellCodes", (req, tenantId) =>
            req.LibraryId.HasValue && req.LibraryId.Value != Guid.Empty
                ? ResourceArn.ForLibrary(tenantId, req.LibraryId.Value)
                : ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Library"));
        Summary(new SearchAccessCodesSummary());
    }

    public override async Task HandleAsync(SearchAccessCodesRequest req, CancellationToken ct)
    {
        var query = new SearchAccessCodesQuery(
            req.LibraryId,
            req.RawCode,
            req.BatchId,
            req.Status,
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
