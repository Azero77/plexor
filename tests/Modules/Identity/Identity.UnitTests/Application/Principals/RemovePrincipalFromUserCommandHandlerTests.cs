using AlphaZero.Modules.Identity.Application.Principals.Commands.RemovePrincipalFromUser;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Repositories;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Application.Principals;

public class RemovePrincipalFromUserCommandHandlerTests
{
    private readonly ITenantUserPrincipalAssignmentRepository _repository = Substitute.For<ITenantUserPrincipalAssignmentRepository>();
    private readonly ILogger<RemovePrincipalFromUserCommandHandler> _logger = Substitute.For<ILogger<RemovePrincipalFromUserCommandHandler>>();
    private readonly RemovePrincipalFromUserCommandHandler _handler;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid PrincipalId = Guid.NewGuid();
    private static readonly string ResourceArn = $"az:course:{TenantId}:courses/course/{Guid.NewGuid()}";

    public RemovePrincipalFromUserCommandHandlerTests()
    {
        _handler = new RemovePrincipalFromUserCommandHandler(_repository, _logger);
    }

    [Fact]
    public async Task Handle_Should_RemoveExactAssignmentByPrincipalId()
    {
        var user = TenantUser.Create(TenantId, "sub", "Ali").Value;
        var principal = Principal.Create(PrincipalId, "plan-role", "hash", "PlanRole", PrincipalType.Role, null, TenantId).Value;
        var assignment = TenantUserPrincipalAssignment.Create(TenantId, user, principal, ResourceArn, DateTime.UtcNow).Value;

        _repository.GetAssignmentAsync(UserId, ResourceArn, PrincipalId, Arg.Any<CancellationToken>())
            .Returns(assignment);

        var result = await _handler.Handle(new RemovePrincipalFromUserCommand(UserId, PrincipalId, ResourceArn), CancellationToken.None);

        result.IsError.Should().BeFalse();
        _repository.Received(1).Remove(assignment);
    }

    [Fact]
    public async Task Handle_Should_ReturnNotFound_WhenNamedPrincipalAssignmentMissing()
    {
        _repository.GetAssignmentAsync(UserId, ResourceArn, PrincipalId, Arg.Any<CancellationToken>())
            .Returns((TenantUserPrincipalAssignment?)null);

        var result = await _handler.Handle(new RemovePrincipalFromUserCommand(UserId, PrincipalId, ResourceArn), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.NotFound);
        _repository.DidNotReceive().Remove(Arg.Any<TenantUserPrincipalAssignment>());
    }

    [Fact]
    public void Validator_Should_RejectEmptyFields()
    {
        var validator = new RemovePrincipalFromUserCommandValidator();

        var result = validator.Validate(new RemovePrincipalFromUserCommand(Guid.Empty, Guid.Empty, ""));

        result.IsValid.Should().BeFalse();
        result.Errors.Should().HaveCount(3);
    }
}
