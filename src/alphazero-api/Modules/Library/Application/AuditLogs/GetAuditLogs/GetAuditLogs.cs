using System.Text.Json;
using AlphaZero.Modules.Library.Application.Queries;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Library.Application.AuditLogs.GetAuditLogs;

public record LibraryAuditLogDto(
    Guid Id,
    Guid EventId,
    Guid AggregateId,
    Guid? LibraryId,
    Guid? ActorUserId,
    string Action,
    JsonElement Payload,
    DateTime OccurredAt);

public static class LibraryAuditActionParser
{
    public static readonly string[] ValidActions =
    [
        "Generated",
        "Distributed",
        "Sold",
        "Redeemed",
        "Voided",
        "Expired"
    ];

    public static bool TryNormalizeToStoredAction(string? action, out string? storedAction)
    {
        storedAction = null;
        if (string.IsNullOrWhiteSpace(action))
            return true;

        var trimmed = action.Trim();
        if (string.Equals(trimmed, "Generated", StringComparison.OrdinalIgnoreCase))
        {
            // Domain event AccessCodeMintedDomainEvent projects Action = "Minted" into LibraryAuditLogs.
            storedAction = "Minted";
            return true;
        }

        var match = ValidActions.FirstOrDefault(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return false;

        storedAction = match;
        return true;
    }
}

public record GetAuditLogsQuery(
    Guid? LibraryId,
    string? Action,
    DateOnly? From,
    DateOnly? To,
    int Page = 1,
    int PerPage = 50
) : IRequest<ErrorOr<PagedResult<LibraryAuditLogDto>>>;

public class GetAuditLogsQueryValidator : AbstractValidator<GetAuditLogsQuery>
{
    public GetAuditLogsQueryValidator()
    {
        RuleFor(x => x.LibraryId)
            .Must(id => !id.HasValue || id.Value != Guid.Empty)
            .WithMessage("LibraryId cannot be an empty GUID.");

        RuleFor(x => x.Action)
            .Must(a => LibraryAuditActionParser.TryNormalizeToStoredAction(a, out _))
            .WithMessage("Action must be one of: Generated, Distributed, Sold, Redeemed, Voided, Expired.");

        RuleFor(x => x.Page)
            .GreaterThanOrEqualTo(1);

        RuleFor(x => x.PerPage)
            .InclusiveBetween(1, 100);
    }
}

public sealed class GetAuditLogsQueryHandler(ILibraryQueryService queryService)
    : IRequestHandler<GetAuditLogsQuery, ErrorOr<PagedResult<LibraryAuditLogDto>>>
{
    public async Task<ErrorOr<PagedResult<LibraryAuditLogDto>>> Handle(
        GetAuditLogsQuery request,
        CancellationToken cancellationToken)
    {
        if (!LibraryAuditActionParser.TryNormalizeToStoredAction(request.Action, out var storedAction))
        {
            return Error.Validation("AuditLog.InvalidAction", "Action must be one of: Generated, Distributed, Sold, Redeemed, Voided, Expired.");
        }

        return await queryService.GetAuditLogsAsync(
            request.LibraryId,
            storedAction,
            request.From,
            request.To,
            request.Page,
            request.PerPage,
            cancellationToken);
    }
}
