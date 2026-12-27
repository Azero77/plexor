using AlphaZero.Modules.Library.Application.Queries;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Library.Application.AccessCodes.Queries.SearchAccessCodes;

public record SearchAccessCodesQuery(
    Guid? LibraryId,
    string? RawCode,
    Guid? BatchId,
    string? Status,
    int Page = 1,
    int PerPage = 25
) : IRequest<ErrorOr<PagedResult<AccessCodeSummaryDto>>>;

public class SearchAccessCodesQueryValidator : AbstractValidator<SearchAccessCodesQuery>
{
    public SearchAccessCodesQueryValidator()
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

        RuleFor(x => x.Page)
            .GreaterThanOrEqualTo(1);

        RuleFor(x => x.PerPage)
            .InclusiveBetween(1, 100);
    }
}

public sealed class SearchAccessCodesQueryHandler(
    ILibraryQueryService queryService,
    IPasswordHasher passwordHasher)
    : IRequestHandler<SearchAccessCodesQuery, ErrorOr<PagedResult<AccessCodeSummaryDto>>>
{
    public async Task<ErrorOr<PagedResult<AccessCodeSummaryDto>>> Handle(
        SearchAccessCodesQuery request,
        CancellationToken cancellationToken)
    {
        if (!AccessCodeStatusParser.TryParse(request.Status, out var parsedStatus))
        {
            return Error.Validation("AccessCode.InvalidStatus", "Status must be one of: Minted, Distributed, Sold, Redeemed, Voided, Expired.");
        }

        // Exact hash-normalized match only. Never perform substring/LIKE search or log RawCode.
        string? codeHash = null;
        if (!string.IsNullOrWhiteSpace(request.RawCode))
        {
            codeHash = passwordHasher.HashPassword(request.RawCode);
        }

        return await queryService.SearchAccessCodesAsync(
            request.LibraryId,
            codeHash,
            request.BatchId,
            parsedStatus,
            request.Page,
            request.PerPage,
            cancellationToken);
    }
}
