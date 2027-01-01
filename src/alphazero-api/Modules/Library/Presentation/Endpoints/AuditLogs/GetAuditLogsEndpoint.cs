using AlphaZero.Modules.Library.Application.AuditLogs.GetAuditLogs;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using AlphaZero.Shared.Queries;
using FastEndpoints;
using FluentValidation;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Library.Presentation.Endpoints.AuditLogs;

public record GetAuditLogsRequest(
    Guid? LibraryId,
    string? Action,
    DateOnly? From,
    DateOnly? To,
    int Page = 1,
    int PerPage = 50);

public class GetAuditLogsRequestValidator : Validator<GetAuditLogsRequest>
{
    public GetAuditLogsRequestValidator()
    {
        RuleFor(x => x.LibraryId)
            .Must(id => !id.HasValue || id.Value != Guid.Empty)
            .WithMessage("LibraryId cannot be an empty GUID.");

        RuleFor(x => x.Action)
            .Must(a => LibraryAuditActionParser.TryNormalizeToStoredAction(a, out _))
            .WithMessage("Action must be one of: Generated, Distributed, Sold, Redeemed, Voided, Expired.");

        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PerPage).InclusiveBetween(1, 100);
    }
}

public class GetAuditLogsSummary : Summary<GetAuditLogsEndpoint>
{
    public GetAuditLogsSummary()
    {
        Summary = "Gets library inventory audit logs";
        Description = "Retrieves paginated append-only lifecycle audit logs across all inventory actions. Optional libraryId scopes to one library; when omitted, authorizes library:Audit at the tenant level.";
        Response<PagedResult<LibraryAuditLogDto>>(200, "Audit logs retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure (invalid action, empty libraryId, or invalid paging)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing library:Audit permission)");
    }
}

public class GetAuditLogsEndpoint(LibraryModule module)
    : Endpoint<GetAuditLogsRequest, PagedResult<LibraryAuditLogDto>>
{
    public override void Configure()
    {
        Get("/library/audit-logs");
        this.AccessControl("library:Audit", (req, tenantId) =>
            req.LibraryId.HasValue && req.LibraryId.Value != Guid.Empty
                ? ResourceArn.ForLibrary(tenantId, req.LibraryId.Value)
                : ResourceArn.ForTenant(tenantId));
        Description(d => d.WithTags("Library"));
        Summary(new GetAuditLogsSummary());
    }

    public override async Task HandleAsync(GetAuditLogsRequest req, CancellationToken ct)
    {
        var query = new GetAuditLogsQuery(
            req.LibraryId,
            req.Action,
            req.From,
            req.To,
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
