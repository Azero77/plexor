using AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalById;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Application.Principals;

public class GetPrincipalByIdQueryHandlerTests
{
    private readonly IPrincipalRepository _principalRepository = Substitute.For<IPrincipalRepository>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IAuthorizationContextProvider _authContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly GetPrincipalByIdQueryHandler _handler;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid PrincipalId = Guid.NewGuid();

    public GetPrincipalByIdQueryHandlerTests()
    {
        _tenantProvider.GetTenant().Returns(TenantId);
        _authContextProvider.Get(Arg.Any<CancellationToken>()).Returns(new PrincipalUserAuthorizationContext
        {
            Id = Guid.NewGuid(),
            PrincipalId = Guid.NewGuid(),
            AuthenticationMethod = nameof(AuthenticationMethod.Principal),
            TenantId = TenantId,
            PrincipalScope = $"az:*:{TenantId}:*"
        });
        _handler = new GetPrincipalByIdQueryHandler(_principalRepository, _tenantProvider, _authContextProvider);
    }

    [Fact]
    public async Task Handle_Should_ReturnPrincipalDetails_WhenOwnedByTenant()
    {
        var principal = Principal.Create(PrincipalId, "plan-role", "hash", "Plan Role", PrincipalType.Role, null, TenantId).Value;
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns(principal);

        var result = await _handler.Handle(new GetPrincipalByIdQuery(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Id.Should().Be(PrincipalId);
        result.Value.Username.Should().Be("plan-role");
        result.Value.TenantId.Should().Be(TenantId);
        result.Value.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_Should_ReturnPrincipalDetails_IncludingSoftDeletedFlag_WhenRetired()
    {
        var principal = Principal.Create(PrincipalId, "retired", "hash", "Retired", PrincipalType.Role, null, TenantId, isDeleted: true).Value;
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns(principal);

        var result = await _handler.Handle(new GetPrincipalByIdQuery(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenMissing()
    {
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns((Principal?)null);

        var result = await _handler.Handle(new GetPrincipalByIdQuery(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenOwnedByAnotherTenant()
    {
        var principal = Principal.Create(PrincipalId, "other", "hash", "Other", PrincipalType.Role, null, Guid.NewGuid()).Value;
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns(principal);

        var result = await _handler.Handle(new GetPrincipalByIdQuery(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task Handle_Should_ReturnUnauthorized_WhenTenantMissing()
    {
        _tenantProvider.GetTenant().Returns((Guid?)null);

        var result = await _handler.Handle(new GetPrincipalByIdQuery(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Unauthorized);
        result.FirstError.Code.Should().Be("Tenant.NotFound");
        await _principalRepository.DidNotReceive().GetById(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }
}
