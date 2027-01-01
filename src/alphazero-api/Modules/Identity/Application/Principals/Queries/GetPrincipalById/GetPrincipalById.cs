using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalById;

public record PrincipalDetailsDto(
    Guid Id,
    string Username,
    string Name,
    PrincipalType PrincipalType,
    string? PrincipalScopeUrn,
    Guid TenantId,
    bool IsDeleted);

public record GetPrincipalByIdQuery(Guid PrincipalId, Guid? TenantId = null) : IRequest<ErrorOr<PrincipalDetailsDto>>;

public sealed class GetPrincipalByIdQueryHandler : IRequestHandler<GetPrincipalByIdQuery, ErrorOr<PrincipalDetailsDto>>
{
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;

    public GetPrincipalByIdQueryHandler(
        IPrincipalRepository principalRepository,
        ITenantProvider tenantProvider,
        IAuthorizationContextProvider authorizationContextProvider)
    {
        _principalRepository = principalRepository;
        _tenantProvider = tenantProvider;
        _authorizationContextProvider = authorizationContextProvider;
    }

    public async Task<ErrorOr<PrincipalDetailsDto>> Handle(GetPrincipalByIdQuery request, CancellationToken cancellationToken)
    {
        var expectedTenantId = request.TenantId ?? _tenantProvider.GetTenant();
        if (expectedTenantId is not Guid tenantId || tenantId == Guid.Empty)
        {
            return Error.Unauthorized("Tenant.NotFound", "Tenant not found.");
        }

        var principal = await _principalRepository.GetById(request.PrincipalId, cancellationToken);
        if (principal is null)
        {
            return Error.NotFound("Principal.NotFound", "Principal not found.");
        }

        var callerScope = PrincipalAuthorizationHelper.GetCallerScope(_authorizationContextProvider, cancellationToken);
        if (principal.IsGlobal && !PrincipalAuthorizationHelper.IsPlatformCaller(callerScope))
        {
            return Error.NotFound("Principal.NotFound", "Principal not found.");
        }

        if (!principal.IsGlobal && principal.TenantId != tenantId)
        {
            return Error.NotFound("Principal.NotFound", "Principal not found.");
        }

        return new PrincipalDetailsDto(
            principal.Id,
            principal.Username,
            principal.Name,
            principal.PrincipalType,
            principal.PrincipalScope?.Value,
            principal.TenantId,
            principal.IsDeleted);
    }
}
