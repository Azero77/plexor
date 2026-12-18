using AlphaZero.Modules.Identity.Application;
using AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalById;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Infrastructure.Consumers;
using AlphaZero.Modules.Identity.IntegrationEvents;
using ErrorOr;
using MassTransit;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Consumers;

public class GetPrincipalStatusRequestHandlerTests
{
    private readonly IIdentityModule _identityModule = Substitute.For<IIdentityModule>();
    private readonly GetPrincipalStatusRequestHandler _handler;

    private static readonly Guid PrincipalId = Guid.NewGuid();
    private static readonly Guid TenantId = Guid.NewGuid();

    public GetPrincipalStatusRequestHandlerTests()
    {
        _handler = new GetPrincipalStatusRequestHandler(_identityModule);
    }

    [Fact]
    public async Task Consume_Should_RespondWithExistsAndNotDeleted_WhenPrincipalActive()
    {
        var context = Substitute.For<ConsumeContext<GetPrincipalStatusRequest>>();
        context.Message.Returns(new GetPrincipalStatusRequest(PrincipalId, TenantId));

        _identityModule.Send(Arg.Is<GetPrincipalByIdQuery>(q => q.PrincipalId == PrincipalId && q.TenantId == TenantId), Arg.Any<CancellationToken>())
            .Returns(new PrincipalDetailsDto(PrincipalId, "role", "Role", PrincipalType.Role, null, TenantId, IsDeleted: false));

        await _handler.Consume(context);

        await context.Received(1).RespondAsync(Arg.Is<PrincipalStatusResponse>(r =>
            r.PrincipalId == PrincipalId && r.Exists && !r.IsDeleted && r.TenantId == TenantId));
    }

    [Fact]
    public async Task Consume_Should_RespondWithDeletedTrue_WhenPrincipalSoftDeleted()
    {
        var context = Substitute.For<ConsumeContext<GetPrincipalStatusRequest>>();
        context.Message.Returns(new GetPrincipalStatusRequest(PrincipalId, TenantId));

        _identityModule.Send(Arg.Is<GetPrincipalByIdQuery>(q => q.PrincipalId == PrincipalId && q.TenantId == TenantId), Arg.Any<CancellationToken>())
            .Returns(new PrincipalDetailsDto(PrincipalId, "role", "Role", PrincipalType.Role, null, TenantId, IsDeleted: true));

        await _handler.Consume(context);

        await context.Received(1).RespondAsync(Arg.Is<PrincipalStatusResponse>(r =>
            r.PrincipalId == PrincipalId && r.Exists && r.IsDeleted));
    }

    [Fact]
    public async Task Consume_Should_RespondWithExistsFalse_WhenPrincipalMissing()
    {
        var context = Substitute.For<ConsumeContext<GetPrincipalStatusRequest>>();
        context.Message.Returns(new GetPrincipalStatusRequest(PrincipalId, TenantId));

        _identityModule.Send(Arg.Is<GetPrincipalByIdQuery>(q => q.PrincipalId == PrincipalId && q.TenantId == TenantId), Arg.Any<CancellationToken>())
            .Returns(Error.NotFound("Principal.NotFound", "Not found"));

        await _handler.Consume(context);

        await context.Received(1).RespondAsync(Arg.Is<PrincipalStatusResponse>(r =>
            r.PrincipalId == PrincipalId && !r.Exists && !r.IsDeleted));
    }
}
