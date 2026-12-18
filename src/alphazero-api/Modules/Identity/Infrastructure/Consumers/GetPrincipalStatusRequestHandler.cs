using AlphaZero.Modules.Identity.Application;
using AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalById;
using AlphaZero.Modules.Identity.IntegrationEvents;
using MassTransit;

namespace AlphaZero.Modules.Identity.Infrastructure.Consumers;

public class GetPrincipalStatusRequestHandler : IConsumer<GetPrincipalStatusRequest>
{
    private readonly IIdentityModule _identityModule;

    public GetPrincipalStatusRequestHandler(IIdentityModule identityModule)
    {
        _identityModule = identityModule;
    }

    public async Task Consume(ConsumeContext<GetPrincipalStatusRequest> context)
    {
        var msg = context.Message;
        var result = await _identityModule.Send(
            new GetPrincipalByIdQuery(msg.PrincipalId, msg.TenantId),
            context.CancellationToken);

        if (result.IsError)
        {
            await context.RespondAsync(new PrincipalStatusResponse(
                msg.PrincipalId,
                Exists: false,
                IsDeleted: false,
                TenantId: Guid.Empty));
            return;
        }

        var dto = result.Value;
        await context.RespondAsync(new PrincipalStatusResponse(
            dto.Id,
            Exists: true,
            IsDeleted: dto.IsDeleted,
            TenantId: dto.TenantId));
    }
}
