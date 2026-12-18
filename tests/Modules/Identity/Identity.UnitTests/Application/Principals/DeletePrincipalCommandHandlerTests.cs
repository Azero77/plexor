using AlphaZero.Modules.Identity.Application.Principals.Commands.DeletePrincipal;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Infrastructure.Tenats;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Application.Principals;

public class DeletePrincipalCommandHandlerTests
{
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<DeletePrincipalCommandHandler> _logger;
    private readonly DeletePrincipalCommandHandler _handler;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid PrincipalId = Guid.NewGuid();

    public DeletePrincipalCommandHandlerTests()
    {
        _principalRepository = Substitute.For<IPrincipalRepository>();
        _tenantProvider = Substitute.For<ITenantProvider>();
        _tenantProvider.GetTenant().Returns(TenantId);
        _logger = Substitute.For<ILogger<DeletePrincipalCommandHandler>>();
        _handler = new DeletePrincipalCommandHandler(_principalRepository, _tenantProvider, _logger);
    }

    [Fact]
    public async Task Handle_Should_SoftDeletePrincipal_WhenOwnedByTenant()
    {
        var principal = Principal.Create(PrincipalId, "role", "hash", "Role", PrincipalType.Role, null, TenantId).Value;
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns(principal);

        var result = await _handler.Handle(new DeletePrincipalCommand(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        principal.IsDeleted.Should().BeTrue();
        _principalRepository.Received(1).Update(principal);
        _principalRepository.DidNotReceive().Remove(Arg.Any<Principal>());
    }

    [Fact]
    public async Task Handle_Should_BeIdempotent_WhenPrincipalAlreadyDeleted()
    {
        var principal = Principal.Create(PrincipalId, "role", "hash", "Role", PrincipalType.Role, null, TenantId, isDeleted: true).Value;
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns(principal);

        var result = await _handler.Handle(new DeletePrincipalCommand(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        principal.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenPrincipalMissing()
    {
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns((Principal?)null);

        var result = await _handler.Handle(new DeletePrincipalCommand(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
    }

    [Fact]
    public async Task Handle_Should_RejectGlobalPrincipal()
    {
        var principal = Principal.Create(PrincipalId, "student", "hash", "Student", PrincipalType.Role, null, Guid.Empty).Value;
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns(principal);

        var result = await _handler.Handle(new DeletePrincipalCommand(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Principal.GlobalProtected");
        principal.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenPrincipalBelongsToAnotherTenant()
    {
        var principal = Principal.Create(PrincipalId, "role", "hash", "Role", PrincipalType.Role, null, Guid.NewGuid()).Value;
        _principalRepository.GetById(PrincipalId, Arg.Any<CancellationToken>()).Returns(principal);

        var result = await _handler.Handle(new DeletePrincipalCommand(PrincipalId), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        principal.IsDeleted.Should().BeFalse();
    }
}
