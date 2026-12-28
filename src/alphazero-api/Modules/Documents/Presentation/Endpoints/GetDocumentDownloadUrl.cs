using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Documents.Application.Queries.GetDocumentDownloadUrl;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AlphaZero.Modules.Documents.Presentation.Endpoints;

public record GetDocumentDownloadUrlRequest
{
    public Guid DocumentId { get; init; }
    [QueryParam] public string? VariantName { get; init; }
}

public class GetDocumentDownloadUrlSummary : Summary<GetDocumentDownloadUrlEndpoint>
{
    public GetDocumentDownloadUrlSummary()
    {
        Summary = "Generates a download URL for a document";
        Description = "Returns a public CDN URL for public documents (anonymous allowed) or a pre-signed download URL for private documents (authorized for staff with documents:View/content:read or students with an active enrollment in a course referencing the document).";
        Response<GetDocumentDownloadUrlResponse>(200, "URL generated successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Document not found");
    }
}

public class GetDocumentDownloadUrlEndpoint : Endpoint<GetDocumentDownloadUrlRequest, GetDocumentDownloadUrlResponse>
{
    private readonly DocumentsModule _module;
    private readonly IAuthorizationContextProvider _authorizationContextProvider;
    private readonly IPolicyEvaluatorService _policyEvaluatorService;
    private readonly ITenantProvider _tenantProvider;
    private readonly IBus _bus;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;

    public GetDocumentDownloadUrlEndpoint(
        DocumentsModule module,
        IAuthorizationContextProvider authorizationContextProvider,
        IPolicyEvaluatorService policyEvaluatorService,
        ITenantProvider tenantProvider,
        IBus bus,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        _module = module;
        _authorizationContextProvider = authorizationContextProvider;
        _policyEvaluatorService = policyEvaluatorService;
        _tenantProvider = tenantProvider;
        _bus = bus;
        _configuration = configuration;
        _environment = environment;
    }

    public override void Configure()
    {
        Get("/documents/{DocumentId}/download-url");
        AllowAnonymous();
        Description(d => d.WithTags("Documents"));
        Summary(new GetDocumentDownloadUrlSummary());
    }

    public override async Task HandleAsync(GetDocumentDownloadUrlRequest req, CancellationToken ct)
    {
        var accessInfoResult = await _module.Send(new GetDocumentAccessInfoQuery(req.DocumentId), ct);
        if (accessInfoResult.IsError)
        {
            await this.SendErrorResponseAsync(accessInfoResult.Errors, ct);
            return;
        }

        var accessInfo = accessInfoResult.Value;

        if (!accessInfo.IsPublic)
        {
            var bypassIam = (_environment.IsDevelopment() || _environment.IsEnvironment("Testing"))
                && _configuration.GetValue<bool>("Testing:BypassIAM");

            if (!bypassIam)
            {
                if (HttpContext.User?.Identity?.IsAuthenticated != true)
                {
                    await Send.UnauthorizedAsync(ct);
                    return;
                }

                var authResult = _authorizationContextProvider.Get(ct);
                if (authResult.IsError || authResult.Value is null)
                {
                    await Send.ForbiddenAsync(ct);
                    return;
                }

                var tenantId = _tenantProvider.GetTenant();
                if (tenantId is null || tenantId == Guid.Empty)
                {
                    await Send.UnauthorizedAsync(ct);
                    return;
                }

                var lifecycleFailure = await TenantLifecyclePreprocessor.CheckAsync(
                    HttpContext,
                    ct,
                    checkExemptions: false,
                    tenantIdOverride: tenantId.Value);
                if (lifecycleFailure is not null)
                {
                    await this.SendErrorResponseAsync(
                        lifecycleFailure.Value.Errors,
                        lifecycleFailure.Value.StatusCode,
                        ct);
                    return;
                }

                if (tenantId.Value != accessInfo.TenantId)
                {
                    await Send.NotFoundAsync(ct);
                    return;
                }

                var caller = authResult.Value;
                var docArn = ResourceArn.ForDocument(tenantId.Value, req.DocumentId);

                var canViewDocs = await _policyEvaluatorService.Authorize(caller.ForResource("documents:View", docArn));
                var canReadContent = canViewDocs.IsError
                    ? await _policyEvaluatorService.Authorize(caller.ForResource("content:read", docArn))
                    : canViewDocs;

                if (canReadContent.IsError)
                {
                    var client = _bus.CreateRequestClient<CheckActiveDocumentEnrollmentRequest>(TimeSpan.FromSeconds(10));
                    var enrollmentResponse = await client.GetResponse<CheckActiveDocumentEnrollmentResponse>(
                        new CheckActiveDocumentEnrollmentRequest(tenantId.Value, caller.Id, req.DocumentId),
                        ct);

                    if (!enrollmentResponse.Message.Succeeded || !enrollmentResponse.Message.HasActiveEnrollment)
                    {
                        await Send.ForbiddenAsync(ct);
                        return;
                    }
                }
            }
            else
            {
                var lifecycleTenantId = _tenantProvider.GetTenant();
                if (lifecycleTenantId is null || lifecycleTenantId == Guid.Empty)
                {
                    lifecycleTenantId = accessInfo.TenantId;
                }

                var lifecycleFailure = await TenantLifecyclePreprocessor.CheckAsync(
                    HttpContext,
                    ct,
                    checkExemptions: false,
                    tenantIdOverride: lifecycleTenantId.Value);
                if (lifecycleFailure is not null)
                {
                    await this.SendErrorResponseAsync(
                        lifecycleFailure.Value.Errors,
                        lifecycleFailure.Value.StatusCode,
                        ct);
                    return;
                }
            }
        }

        var query = new GetDocumentDownloadUrlQuery(req.DocumentId, req.VariantName);
        var result = await _module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
