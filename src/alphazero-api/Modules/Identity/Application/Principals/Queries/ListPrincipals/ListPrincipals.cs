using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Queries;
using ErrorOr;
using FluentValidation;
using MediatR;

namespace AlphaZero.Modules.Identity.Application.Principals.Queries.ListPrincipals;

public record PrincipalDto(
    Guid Id,
    string Username,
    string Name,
    PrincipalType PrincipalType,
    string? PrincipalScopeUrn,
    bool IsDeleted);

public interface IPrincipalQueryService
{
    Task<PagedResult<PrincipalDto>> ListAsync(
        Guid tenantId,
        string? search,
        PrincipalType? principalType,
        bool includeDeleted,
        int page,
        int perPage,
        CancellationToken cancellationToken = default);
}

public record ListPrincipalsQuery(
    string? Search = null,
    string? PrincipalType = null,
    bool IncludeDeleted = false,
    int Page = 1,
    int PerPage = 25) : IRequest<ErrorOr<PagedResult<PrincipalDto>>>;

public class ListPrincipalsQueryValidator : AbstractValidator<ListPrincipalsQuery>
{
    public ListPrincipalsQueryValidator()
    {
        RuleFor(x => x.Search).MaximumLength(100).When(x => x.Search is not null);
        RuleFor(x => x.PrincipalType)
            .IsEnumName(typeof(PrincipalType), caseSensitive: false)
            .WithMessage("Invalid principal type. Expected 'User' or 'Role'.")
            .When(x => !string.IsNullOrWhiteSpace(x.PrincipalType));
        RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
        RuleFor(x => x.PerPage).InclusiveBetween(1, 100);
    }
}

public sealed class ListPrincipalsQueryHandler : IRequestHandler<ListPrincipalsQuery, ErrorOr<PagedResult<PrincipalDto>>>
{
    private readonly IPrincipalQueryService _principalQueryService;
    private readonly ITenantProvider _tenantProvider;

    public ListPrincipalsQueryHandler(
        IPrincipalQueryService principalQueryService,
        ITenantProvider tenantProvider)
    {
        _principalQueryService = principalQueryService;
        _tenantProvider = tenantProvider;
    }

    public async Task<ErrorOr<PagedResult<PrincipalDto>>> Handle(ListPrincipalsQuery request, CancellationToken cancellationToken)
    {
        var tenantId = _tenantProvider.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
        {
            return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");
        }

        PrincipalType? principalType = null;
        if (!string.IsNullOrWhiteSpace(request.PrincipalType))
        {
            principalType = Enum.Parse<PrincipalType>(request.PrincipalType, ignoreCase: true);
        }

        var search = string.IsNullOrWhiteSpace(request.Search) ? null : request.Search.Trim();

        return await _principalQueryService.ListAsync(
            tenantId.Value,
            search,
            principalType,
            request.IncludeDeleted,
            request.Page,
            request.PerPage,
            cancellationToken);
    }
}
