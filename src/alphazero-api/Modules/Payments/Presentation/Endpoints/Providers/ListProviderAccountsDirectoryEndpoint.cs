using AlphaZero.Modules.Payments.Application.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Payments.Presentation.Endpoints.Providers;

public sealed class ListProviderAccountsDirectoryEndpoint(PaymentsModule module)
    : EndpointWithoutRequest<IReadOnlyList<ProviderDirectoryAccountDto>>
{
    public override void Configure()
    {
        Get("/payments/provider-accounts/directory");
        this.AccessControlAny((_, tenantId) =>
        {
            var requirements = new List<PermissionRequirement>
            {
                new("payments:ManageProviders", ResourceArn.AppUrn),
                new("payments:ManageAcademySettings", ResourceArn.AppUrn),
                new("payments:ViewPlatformAnalytics", ResourceArn.AppUrn),
                new("payments:OpenReview", ResourceArn.AppUrn),
                new("payments:RecordSettlement", ResourceArn.AppUrn),
                new("payments:AdjustLedger", ResourceArn.AppUrn)
            };

            if (tenantId is { } tid && tid != Guid.Empty)
            {
                var tenantArn = ResourceArn.ForTenant(tid);
                requirements.Add(new PermissionRequirement("payments:ViewAnalytics", tenantArn));
                requirements.Add(new PermissionRequirement("payments:OpenReview", tenantArn));
            }

            return requirements;
        });
        Description(d => d.WithTags("Payments - Providers"));
        Summary(s =>
        {
            s.Summary = "List provider accounts and currency routes directory";
            s.Description = "Returns configured provider accounts and currency routes without secret names unless the caller holds payments:ManageProviders.";
        });
    }

    public override async Task HandleAsync(CancellationToken ct)
    {
        // Only include secret names when explicitly authorized by payments:ManageProviders.
        // IAMDevPreprocessor never sets MatchedPermission, so secret names stay omitted in bypass mode.
        var includeSecretNames = string.Equals(HttpContext.GetMatchedPermission(), "payments:ManageProviders", StringComparison.Ordinal);
        var result = await module.Send(new ListProviderDirectory(includeSecretNames), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
