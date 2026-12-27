using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed class ListProviderAccountsDirectoryEndpoint(PaymentsModule module)
    : EndpointWithoutRequest<IReadOnlyList<ProviderDirectoryAccountDto>>
{
    public override void Configure()
    {
        Get("/payments/provider-accounts/directory");
        Description(d => d.WithTags("Payments - Providers"));
        Summary(s =>
        {
            s.Summary = "List provider accounts and currency routes directory";
            s.Description = "Returns configured provider accounts and currency routes without secret names unless the caller holds payments:ManageProviders.";
        });
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        var requirements = new List<(string Permission, ResourceArn Resource)>
        {
            ("payments:ManageProviders", ResourceArn.AppUrn),
            ("payments:ManageAcademySettings", ResourceArn.AppUrn),
            ("payments:ViewPlatformAnalytics", ResourceArn.AppUrn),
            ("payments:OpenReview", ResourceArn.AppUrn),
            ("payments:RecordSettlement", ResourceArn.AppUrn),
            ("payments:AdjustLedger", ResourceArn.AppUrn)
        };

        var tenantProvider = HttpContext.RequestServices.GetService<ITenantProvider>();
        var tenantId = User.ToTenantUserDTO()?.TenantId is { } userTid && userTid != Guid.Empty
            ? userTid
            : User.ToPrincipalDTO()?.TenantId is { } principalTid && principalTid != Guid.Empty
                ? principalTid
                : tenantProvider?.GetTenant();

        if (tenantId is { } tid && tid != Guid.Empty)
        {
            var tenantArn = ResourceArn.ForTenant(tid);
            requirements.Add(("payments:ViewAnalytics", tenantArn));
            requirements.Add(("payments:OpenReview", tenantArn));
        }

        var auth = await PaymentsMultiPermissionAuth.AuthorizeAnyAsync(HttpContext, User, requirements, ct);
        if (auth.IsError)
        {
            await this.SendErrorResponseAsync(auth.Errors, ct);
            return;
        }

        // Only include secret names when explicitly authorized by payments:ManageProviders.
        // In Testing:BypassIAM mode auth.Value is empty, so secret names stay omitted.
        var includeSecretNames = string.Equals(auth.Value, "payments:ManageProviders", StringComparison.Ordinal);
        var result = await module.Send(new ListProviderDirectory(includeSecretNames), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
