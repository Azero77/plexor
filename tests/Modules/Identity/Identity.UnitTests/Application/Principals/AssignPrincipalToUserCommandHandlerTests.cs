using AlphaZero.Modules.Identity.Application.Principals.Commands.AssignPrincipalToUser;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Modules.Identity.UnitTests.Domain.Services;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using System.Linq.Expressions;
using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Identity.UnitTests.Application.Principals;

public class AssignPrincipalToUserCommandHandlerTests
{
    private readonly ITenantUserPrincipalAssignmentRepository _assignmentRepository;
    private readonly IRepository<TenantUser> _userRepository;
    private readonly IPrincipalRepository _principalRepository;
    private readonly ITenantProvider _tenantProvider;
    private readonly ILogger<AssignPrincipalToUserCommandHandler> _logger;
    private readonly AssignPrincipalToUserCommandHandler _handler;

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid PrincipalId = Guid.NewGuid();
    private static readonly string ResourceArn = "az:course:tenant:courses/course/101";

    public AssignPrincipalToUserCommandHandlerTests()
    {
        _assignmentRepository = Substitute.For<ITenantUserPrincipalAssignmentRepository>();
        _userRepository = Substitute.For<IRepository<TenantUser>>();
        _principalRepository = Substitute.For<IPrincipalRepository>();
        _tenantProvider = Substitute.For<ITenantProvider>();
        _logger = Substitute.For<ILogger<AssignPrincipalToUserCommandHandler>>();
        _handler = new AssignPrincipalToUserCommandHandler(
            _assignmentRepository, _userRepository, _principalRepository, _tenantProvider, _logger,new Clock());
    }

    [Fact]
    public async Task Handle_Should_CreateAssignment_WhenValid()
    {
        // Arrange
        _tenantProvider.GetTenant().Returns(TenantId);
        _assignmentRepository.Get(Arg.Any<Expression<Func<TenantUserPrincipalAssignment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new List<TenantUserPrincipalAssignment>());

        var user = TenantUser.Create(TenantId, "sub", "Ali").Value;
        var principal = Principal.Create(PrincipalId, "role", "hash", "Role", PrincipalType.Role, null, TenantId).Value;

        _userRepository.GetById(UserId).Returns(user);
        _principalRepository.GetById(PrincipalId).Returns(principal);

        var command = new AssignPrincipalToUserCommand(UserId, PrincipalId, ResourceArn);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        _assignmentRepository.Received(1).Add(Arg.Is<TenantUserPrincipalAssignment>(a => 
            a.TenantUser == user && a.Principal == principal && a.Resource.Value == ResourceArn.ToLowerInvariant()));
    }

    [Fact]
    public async Task Handle_Should_DeleteAndRecreateAssignment_WhenAssignmentAlreadyExists()
    {
        // Arrange
        _tenantProvider.GetTenant().Returns(TenantId);

        var user = TenantUser.Create(TenantId, "sub", "Ali").Value;
        var principal = Principal.Create(PrincipalId, "role", "hash", "Role", PrincipalType.Role, null, TenantId).Value;
        var oldExpiry = DateTimeOffset.UtcNow.AddDays(-1);
        var newExpiry = DateTimeOffset.UtcNow.AddDays(30);
        var existing = TenantUserPrincipalAssignment.Create(TenantId, user, principal, ResourceArn, DateTime.UtcNow.AddDays(-31), oldExpiry).Value;

        _assignmentRepository.Get(Arg.Any<Expression<Func<TenantUserPrincipalAssignment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new List<TenantUserPrincipalAssignment> { existing });
        _userRepository.GetById(UserId).Returns(user);
        _principalRepository.GetById(PrincipalId).Returns(principal);

        var command = new AssignPrincipalToUserCommand(UserId, PrincipalId, ResourceArn, newExpiry);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        result.Value.Should().NotBe(existing.Id);
        _assignmentRepository.Received(1).Remove(existing);
        _assignmentRepository.Received(1).Add(Arg.Is<TenantUserPrincipalAssignment>(a =>
            a.Id == result.Value && a.ExpiresAt == newExpiry));
    }

    [Fact]
    public async Task Handle_Should_FallbackToResourceArnTenantId_WhenTenantProviderReturnsNull()
    {
        // Arrange
        _tenantProvider.GetTenant().Returns((Guid?)null);
        var customTenantId = Guid.NewGuid();
        var arnWithTenant = $"az:course:{customTenantId}:courses/course/101";

        _assignmentRepository.Get(Arg.Any<Expression<Func<TenantUserPrincipalAssignment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new List<TenantUserPrincipalAssignment>());

        var user = TenantUser.Create(customTenantId, "sub", "Ali").Value;
        var principal = Principal.Create(PrincipalId, "role", "hash", "Role", PrincipalType.Role, null, customTenantId).Value;

        _userRepository.GetById(UserId).Returns(user);
        _principalRepository.GetById(PrincipalId).Returns(principal);

        var command = new AssignPrincipalToUserCommand(UserId, PrincipalId, arnWithTenant);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeFalse();
        _assignmentRepository.Received(1).Add(Arg.Is<TenantUserPrincipalAssignment>(a => 
            a.TenantId == customTenantId));
    }

    [Fact]
    public async Task Handle_Should_RejectDeletedPrincipal_WhenPrincipalIsSoftDeleted()
    {
        // Arrange
        _tenantProvider.GetTenant().Returns(TenantId);
        _assignmentRepository.Get(Arg.Any<Expression<Func<TenantUserPrincipalAssignment, bool>>>(), Arg.Any<CancellationToken>())
            .Returns(new List<TenantUserPrincipalAssignment>());

        var user = TenantUser.Create(TenantId, "sub", "Ali").Value;
        var principal = Principal.Create(PrincipalId, "role", "hash", "Role", PrincipalType.Role, null, TenantId, isDeleted: true).Value;

        _userRepository.GetById(UserId).Returns(user);
        _principalRepository.GetById(PrincipalId).Returns(principal);

        var command = new AssignPrincipalToUserCommand(UserId, PrincipalId, ResourceArn);

        // Act
        var result = await _handler.Handle(command, CancellationToken.None);

        // Assert
        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Principal.Deleted");
        _assignmentRepository.DidNotReceive().Add(Arg.Any<TenantUserPrincipalAssignment>());
    }
}
