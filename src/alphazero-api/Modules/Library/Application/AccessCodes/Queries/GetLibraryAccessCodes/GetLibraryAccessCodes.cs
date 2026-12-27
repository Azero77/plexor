using AlphaZero.Modules.Library.Application.Queries;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Library.Application.AccessCodes.Queries.GetLibraryAccessCodes;

public record GetLibraryAccessCodesQuery(
    Guid LibraryId,
    string? Status,
    Guid? BatchId,
    int Page = 1,
    int PerPage = 25
) : IRequest<ErrorOr<PagedResult<AccessCodeSummaryDto>>>;

public class GetLibraryAccessCodesQueryValidator : AbstractValidator<GetLibraryAccessCodesQuery>
{
    public GetLibraryAccessCodesQueryValidator()
    {
        RuleFor(x => x.LibraryId)
            .NotEmpty()
            .WithMessage("LibraryId is required.");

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

public sealed class GetLibraryAccessCodesQueryHandler(ILibraryQueryService queryService)
    : IRequestHandler<GetLibraryAccessCodesQuery, ErrorOr<PagedResult<AccessCodeSummaryDto>>>
{
    public async Task<ErrorOr<PagedResult<AccessCodeSummaryDto>>> Handle(
        GetLibraryAccessCodesQuery request,
        CancellationToken cancellationToken)
    {
        if (!AccessCodeStatusParser.TryParse(request.Status, out var parsedStatus))
        {
            return Error.Validation("AccessCode.InvalidStatus", "Status must be one of: Minted, Distributed, Sold, Redeemed, Voided, Expired.");
        }

        return await queryService.SearchAccessCodesAsync(
            request.LibraryId,
            codeHash: null,
            request.BatchId,
            parsedStatus,
            request.Page,
            request.PerPage,
            cancellationToken);
    }
}
