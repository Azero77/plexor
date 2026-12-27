using AlphaZero.Modules.Identity.Application.Users.Commands.ResetMainDeviceCooldown;
using AlphaZero.Modules.Identity.Application.Users.Queries.GetUserDevices;
using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ReturnsExtensions;

namespace AlphaZero.Modules.Identity.UnitTests.Application.Users;

public class DeviceManagementTests
{
    private readonly IRepository<TenantUser> _userRepository = Substitute.For<IRepository<TenantUser>>();
    private readonly ITenantProvider _tenantProvider = Substitute.For<ITenantProvider>();
    private readonly IAuthorizationContextProvider _authorizationContextProvider = Substitute.For<IAuthorizationContextProvider>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly ILogger<ResetMainDeviceCooldownCommandHandler> _logger = Substitute.For<ILogger<ResetMainDeviceCooldownCommandHandler>>();

    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid ActorId = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    public DeviceManagementTests()
    {
        _tenantProvider.GetTenant().Returns(TenantId);
        _clock.Now.Returns(Now);
        _authorizationContextProvider.Get(Arg.Any<CancellationToken>())
            .Returns(new PrincipalUserAuthorizationContext
            {
                Id = ActorId,
                PrincipalId = ActorId,
                TenantId = TenantId,
                AuthenticationMethod = nameof(AuthenticationMethod.Principal)
            });
    }

    [Fact]
    public void ResetMainDeviceCooldown_Should_AllowImmediateMainDeviceSwitch()
    {
        var user = TenantUser.Create(TenantId, "kc-sub", "Student").Value;
        user.RegisterDevice("Old Phone", DevicePlatform.Android, "key-1", Now);
        user.RegisterDevice("New Phone", DevicePlatform.Ios, "key-2", Now);
        var oldDevice = user.Devices.First();
        var newDevice = user.Devices.Last();

        user.SetMainDevice(oldDevice.Id, Now, skipCooldown: true).IsError.Should().BeFalse();
        user.SetMainDevice(newDevice.Id, Now.AddDays(1)).FirstError.Code.Should().Be("Device.Cooldown");

        user.ResetMainDeviceCooldown();

        user.LastMainDeviceSwitchDate.Should().BeNull();
        user.SetMainDevice(newDevice.Id, Now.AddDays(1)).IsError.Should().BeFalse();
        user.MainDeviceId.Should().Be(newDevice.Id);
    }

    [Fact]
    public async Task ResetMainDeviceCooldownHandler_Should_ClearCooldown_AndUpdateUser()
    {
        var user = TenantUser.Create(TenantId, "kc-sub", "Student").Value;
        user.RegisterDevice("Old Phone", DevicePlatform.Android, "key-1", Now);
        user.SetMainDevice(user.Devices.First().Id, Now, skipCooldown: true);
        _userRepository.GetById(user.Id).Returns(user);

        var handler = new ResetMainDeviceCooldownCommandHandler(
            _userRepository, _tenantProvider, _authorizationContextProvider, _clock, _logger);

        var result = await handler.Handle(new ResetMainDeviceCooldownCommand(user.Id), CancellationToken.None);

        result.IsError.Should().BeFalse();
        user.LastMainDeviceSwitchDate.Should().BeNull();
        _userRepository.Received(1).Update(user);
    }

    [Fact]
    public async Task ResetMainDeviceCooldownHandler_Should_ReturnNotFound_ForCrossTenantUser()
    {
        var otherTenantUser = TenantUser.Create(Guid.NewGuid(), "kc-sub-other", "Other Student").Value;
        _userRepository.GetById(otherTenantUser.Id).Returns(otherTenantUser);

        var handler = new ResetMainDeviceCooldownCommandHandler(
            _userRepository, _tenantProvider, _authorizationContextProvider, _clock, _logger);

        var result = await handler.Handle(new ResetMainDeviceCooldownCommand(otherTenantUser.Id), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("User.NotFound");
        _userRepository.DidNotReceive().Update(Arg.Any<TenantUser>());
    }

    [Fact]
    public async Task ResetMainDeviceCooldownHandler_Should_ReturnUnauthorized_WhenTenantMissing()
    {
        _tenantProvider.GetTenant().ReturnsNull();

        var handler = new ResetMainDeviceCooldownCommandHandler(
            _userRepository, _tenantProvider, _authorizationContextProvider, _clock, _logger);

        var result = await handler.Handle(new ResetMainDeviceCooldownCommand(Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Tenant.NotFound");
    }

    [Fact]
    public async Task GetUserDevicesHandler_Should_DelegateToQueryService()
    {
        var userId = Guid.NewGuid();
        var mainDeviceId = Guid.NewGuid();
        var secondaryDeviceId = Guid.NewGuid();
        IReadOnlyList<UserDeviceDto> expected =
        [
            new UserDeviceDto(mainDeviceId, "Main Phone", DevicePlatform.Android, Now, true),
            new UserDeviceDto(secondaryDeviceId, "Laptop", DevicePlatform.Web, Now.AddMinutes(5), false)
        ];

        var queryService = Substitute.For<IUserDeviceQueryService>();
        queryService.GetByTenantUserIdAsync(userId, Arg.Any<CancellationToken>())
            .Returns(ErrorOr.ErrorOrFactory.From(expected));

        var handler = new GetUserDevicesQueryHandler(queryService);

        var result = await handler.Handle(new GetUserDevicesQuery(userId), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().HaveCount(2);
        result.Value.Single(d => d.Id == mainDeviceId).IsMainDevice.Should().BeTrue();
        result.Value.Single(d => d.Id == secondaryDeviceId).IsMainDevice.Should().BeFalse();
    }

    [Fact]
    public async Task GetUserDevicesHandler_Should_ReturnNotFound_WhenUserMissing()
    {
        var queryService = Substitute.For<IUserDeviceQueryService>();
        queryService.GetByTenantUserIdAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(ErrorOr.Error.NotFound("User.NotFound", "User not found."));
        var handler = new GetUserDevicesQueryHandler(queryService);

        var result = await handler.Handle(new GetUserDevicesQuery(Guid.NewGuid()), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("User.NotFound");
    }
}
