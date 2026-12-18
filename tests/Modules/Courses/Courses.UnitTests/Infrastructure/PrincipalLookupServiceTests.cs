using AlphaZero.Modules.Courses.Infrastructure.RequestResponseMessaging;
using AlphaZero.Modules.Identity.IntegrationEvents;
using FluentAssertions;
using MassTransit;
using Xunit;

namespace AlphaZero.Modules.Courses.UnitTests.Infrastructure;

public class PrincipalLookupServiceTests : IDisposable
{
    private readonly IBusControl _moduleBus;
    private readonly PrincipalLookupService _service;

    private readonly Guid PrincipalId = Guid.NewGuid();
    private readonly Guid TenantId = Guid.NewGuid();

    private PrincipalStatusResponse _nextResponse;

    public PrincipalLookupServiceTests()
    {
        _nextResponse = new PrincipalStatusResponse(PrincipalId, Exists: true, IsDeleted: false, TenantId);

        var busControl = Bus.Factory.CreateUsingInMemory(cfg =>
        {
            cfg.ReceiveEndpoint("get-principal-status", e =>
                e.Handler<GetPrincipalStatusRequest>(ctx => ctx.RespondAsync(_nextResponse)));
        });

        busControl.Start();
        _moduleBus = busControl;
        _service = new PrincipalLookupService(_moduleBus);
    }

    public void Dispose() => _moduleBus.StopAsync().GetAwaiter().GetResult();

    [Fact]
    public async Task GetPrincipalStatusAsync_ShouldReturnActivePrincipal_WhenExistsAndNotDeleted()
    {
        _nextResponse = new PrincipalStatusResponse(PrincipalId, Exists: true, IsDeleted: false, TenantId);

        var result = await _service.GetPrincipalStatusAsync(PrincipalId, TenantId);

        result.IsError.Should().BeFalse();
        result.Value.Exists.Should().BeTrue();
        result.Value.IsDeleted.Should().BeFalse();
        result.Value.TenantId.Should().Be(TenantId);
    }

    [Fact]
    public async Task GetPrincipalStatusAsync_ShouldReturnDeletedFlag_WhenPrincipalSoftDeleted()
    {
        _nextResponse = new PrincipalStatusResponse(PrincipalId, Exists: true, IsDeleted: true, TenantId);

        var result = await _service.GetPrincipalStatusAsync(PrincipalId, TenantId);

        result.IsError.Should().BeFalse();
        result.Value.Exists.Should().BeTrue();
        result.Value.IsDeleted.Should().BeTrue();
    }

    [Fact]
    public async Task GetPrincipalStatusAsync_ShouldReturnNotExists_WhenMissing()
    {
        _nextResponse = new PrincipalStatusResponse(PrincipalId, Exists: false, IsDeleted: false, Guid.Empty);

        var result = await _service.GetPrincipalStatusAsync(PrincipalId, TenantId);

        result.IsError.Should().BeFalse();
        result.Value.Exists.Should().BeFalse();
    }
}
