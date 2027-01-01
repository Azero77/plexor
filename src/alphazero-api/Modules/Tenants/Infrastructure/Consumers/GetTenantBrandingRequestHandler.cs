using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Application.Tenants.Queries.GetTenant;
using AlphaZero.Modules.Tenants.IntegrationEvents;
using MassTransit;

namespace AlphaZero.Modules.Tenants.Infrastructure.Consumers;

public sealed class GetTenantBrandingRequestHandler(ITenantsModule tenantsModule)
    : IConsumer<GetTenantBrandingRequest>
{
    public async Task Consume(ConsumeContext<GetTenantBrandingRequest> context)
    {
        var result = await tenantsModule.Send(
            new GetTenantQuery(context.Message.TenantId),
            context.CancellationToken);

        if (result.IsError)
        {
            await context.RespondAsync(new TenantBrandingResponse(
                context.Message.TenantId,
                Found: false,
                Name: string.Empty,
                LogoUrl: null,
                PrimaryColor: string.Empty));
            return;
        }

        var tenant = result.Value;
        await context.RespondAsync(new TenantBrandingResponse(
            tenant.Id,
            Found: true,
            tenant.Name,
            tenant.LogoUrl,
            tenant.PrimaryColor));
    }
}
