using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using FluentAssertions;
using MassTransit;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Services;

public class ContextualAuthorizationRouterTests
{
    private readonly IBus _bus = Substitute.For<IBus>();
    private readonly IRequestClient<AuthorizeContextualActionRequest> _client =
        Substitute.For<IRequestClient<AuthorizeContextualActionRequest>>();
    private readonly ContextualAuthorizationRouter _router;

    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private readonly Guid _courseId = Guid.NewGuid();

    public ContextualAuthorizationRouterTests()
    {
        _router = new ContextualAuthorizationRouter(_bus, NullLogger<ContextualAuthorizationRouter>.Instance);
    }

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
        Uri? capturedDestination = null;
        RequestTimeout capturedTimeout = default;

        _bus.CreateRequestClient<AuthorizeContextualActionRequest>(
                Arg.Do<Uri>(u => capturedDestination = u),
                Arg.Do<RequestTimeout>(t => capturedTimeout = t))
            .Returns(_client);

        var response = Substitute.For<Response<AuthorizeContextualActionResponse>>();
        response.Message.Returns(new AuthorizeContextualActionResponse(Allowed: true));
        _client.GetResponse<AuthorizeContextualActionResponse>(
                Arg.Any<AuthorizeContextualActionRequest>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(response));

        var result = await _router.AuthorizeAsync(ValidRequest(), CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Allowed.Should().BeTrue();
        capturedDestination.Should().Be(new Uri("queue:auth-courses"));
        capturedTimeout.Should().Be(RequestTimeout.After(s: 5));
    }

    [Fact]
    public async Task AuthorizeAsync_ShouldDeny_WhenContextArnBelongsToDifferentTenant()
    {
        var otherTenantCourse = ResourceArn.ForCourse(Guid.NewGuid(), _courseId).ToString();

        var result = await _router.AuthorizeAsync(ValidRequest(contextArn: otherTenantCourse), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
        _bus.DidNotReceive().CreateRequestClient<AuthorizeContextualActionRequest>(
            Arg.Any<Uri>(), Arg.Any<RequestTimeout>());
    }

    [Fact]
    public async Task AuthorizeAsync_ShouldDeny_WhenTargetArnBelongsToDifferentTenant()
    {
        var otherTenantVideo = ResourceArn.ForVideo(Guid.NewGuid(), Guid.NewGuid()).ToString();

        var result = await _router.AuthorizeAsync(ValidRequest(targetArn: otherTenantVideo), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.Denied");
        _bus.DidNotReceive().CreateRequestClient<AuthorizeContextualActionRequest>(
            Arg.Any<Uri>(), Arg.Any<RequestTimeout>());
    }

    [Fact]
    public async Task AuthorizeAsync_ShouldReject_WhenContextArnIsMalformed()
    {
        var result = await _router.AuthorizeAsync(ValidRequest(contextArn: "not-an-arn"), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.InvalidContextArn");
        _bus.DidNotReceive().CreateRequestClient<AuthorizeContextualActionRequest>(
            Arg.Any<Uri>(), Arg.Any<RequestTimeout>());
    }

    [Fact]
    public async Task AuthorizeAsync_ShouldFailClosedWith503_WhenQueueMissingOrTimeoutOrFault()
    {
        _bus.CreateRequestClient<AuthorizeContextualActionRequest>(
                Arg.Any<Uri>(), Arg.Any<RequestTimeout>())
            .Returns(_client);

        _client.GetResponse<AuthorizeContextualActionResponse>(
                Arg.Any<AuthorizeContextualActionRequest>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new RequestTimeoutException("timed out"));

        var result = await _router.AuthorizeAsync(ValidRequest(), CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.NumericType.Should().Be(503);
        result.FirstError.Code.Should().Be("ContextualAuthorization.Unavailable");
    }
}
