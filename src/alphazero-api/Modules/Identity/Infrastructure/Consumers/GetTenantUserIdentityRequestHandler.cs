using AlphaZero.Modules.Identity.Application;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.IntegrationEvents;
using Autofac;
using MassTransit;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Identity.Infrastructure.Consumers;

public sealed class GetTenantUserIdentityRequestHandler(IIdentityModule identityModule)
    : IConsumer<GetTenantUserIdentityRequest>
{
    public async Task Consume(ConsumeContext<GetTenantUserIdentityRequest> context)
    {
        var msg = context.Message;
        using var scope = identityModule.CreateScope();
        var db = scope.Resolve<AppDbContext>();

        var identityId = await db.TenantUsers
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(u => u.Id == msg.TenantUserId && u.TenantId == msg.TenantId)
            .Select(u => u.IdentityId)
            .FirstOrDefaultAsync(context.CancellationToken);

        if (!string.IsNullOrWhiteSpace(identityId))
        {
            await context.RespondAsync(new TenantUserIdentityResponse(
                msg.TenantUserId,
                Exists: true,
                GlobalUserId: identityId,
                IsLocalPrincipal: false));
            return;
        }

        var isLocalUserPrincipal = await db.Principals
            .IgnoreQueryFilters()
            .AsNoTracking()
            .AnyAsync(
                p => p.Id == msg.TenantUserId &&
                     p.TenantId == msg.TenantId &&
                     p.PrincipalType == PrincipalType.User &&
                     !p.IsDeleted,
                context.CancellationToken);

        await context.RespondAsync(new TenantUserIdentityResponse(
            msg.TenantUserId,
            Exists: isLocalUserPrincipal,
            GlobalUserId: null,
            IsLocalPrincipal: isLocalUserPrincipal));
    }
}
