using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Services;

public class ContextualAuthorizationRouterTests : IDisposable
{
    private readonly IBusControl _bus;
    private readonly ContextualAuthorizationRouter _router;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();
    private int _coursesCalls;

    public ContextualAuthorizationRouterTests()
    {
        _bus = Bus.Factory.CreateUsingInMemory(cfg =>
        {
            cfg.ReceiveEndpoint("auth-courses", e =>
                e.Handler<AuthorizeContextualActionRequest>(ctx =>
                {
                    Interlocked.Increment(ref _coursesCalls);
                    return ctx.RespondAsync(new AuthorizeContextualActionResponse(Allowed: true));
                }));

            cfg.ReceiveEndpoint("auth-faults", e =>
                e.Handler<AuthorizeContextualActionRequest>(_ =>
                    throw new InvalidOperationException("consumer boom")));
        });

        _bus.Start();
        _router = new ContextualAuthorizationRouter(_bus, NullLogger<ContextualAuthorizationRouter>.Instance);
    }

    public void Dispose() => _bus.StopAsync().GetAwaiter().GetResult();

    private AuthorizeContextualActionRequest ValidRequest(string? contextArn = null, string? targetArn = null) =>
        new(
            _tenantId,
            _userId,
            "Principal",
            contextArn ?? ResourceArn.ForCourse(_tenantId, _courseId).ToString(),
            targetArn,
            "video:Upload");

    [Fact]
    public async Task AuthorizeAsync_ShouldDispatchToModuleKeyQueue_WithFiveSecondTimeout()
    {
        ContextualAuthorizationRouter.RequestTimeout.Should().Be(TimeSpan.FromSeconds(5));

        var result = await _router.AuthorizeAsync(ValidRequest(), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Allowed.Should().BeTrue();
        _coursesCalls.Should().Be(1);
    }

    [Fact]
    public async Task AuthorizeAsync_ShouldDeny_WhenContextArnBelongsToDifferentTenant()
    {
        var otherTenantCourse = ResourceArn.ForCourse(Guid.NewGuid(), _courseId).ToString();

        var result = await _router.AuthorizeAsync(ValidRequest(contextArn: otherTenantCourse), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
        _coursesCalls.Should().Be(0);
    }

    [Fact]
    public async Task AuthorizeAsync_ShouldDeny_WhenTargetArnBelongsToDifferentTenant()
    {
        var otherTenantVideo = ResourceArn.ForVideo(Guid.NewGuid(), Guid.NewGuid()).ToString();

        var result = await _router.AuthorizeAsync(ValidRequest(targetArn: otherTenantVideo), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
        _coursesCalls.Should().Be(0);
    }

    [Fact]
    public async Task AuthorizeAsync_ShouldReject_WhenContextArnIsMalformed()
    {
        var result = await _router.AuthorizeAsync(ValidRequest(contextArn: "not-an-arn"), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.InvalidContextArn");
        _coursesCalls.Should().Be(0);
    }

    [Fact]
    public async Task AuthorizeAsync_ShouldFailClosedWith503_WhenConsumerFaults()
    {
        var faultArn = ResourceArn.Create("fault", _tenantId.ToString(), $"faults/item/{Guid.NewGuid()}").Value.ToString();

        var result = await _router.AuthorizeAsync(ValidRequest(contextArn: faultArn), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.NumericType.Should().Be(503);
        result.FirstError.Code.Should().Be("ContextualAuthorization.Unavailable");
    }
}
