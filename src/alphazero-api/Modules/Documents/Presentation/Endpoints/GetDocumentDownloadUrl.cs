using AlphaZero.Modules.Documents.Application.Queries.GetDocumentDownloadUrl;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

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
        Description = "Returns a public CDN URL for public documents (anonymous allowed) or a pre-signed download URL for private documents (authorized for staff with documents:View or students with an active enrollment in a course referencing the document).";
        Response<GetDocumentDownloadUrlResponse>(200, "URL generated successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Document not found");
    }
}

public class GetDocumentDownloadUrlEndpoint(DocumentsModule module)
    : Endpoint<GetDocumentDownloadUrlRequest, GetDocumentDownloadUrlResponse>
{
    public override void Configure()
    {
        Get("/documents/{DocumentId}/download-url");
        AllowAnonymous();
        Description(d => d.WithTags("Documents"));
        Summary(new GetDocumentDownloadUrlSummary());
    }

    public override async Task HandleAsync(GetDocumentDownloadUrlRequest req, CancellationToken ct)
    {
        var result = await module.Send(new GetDocumentDownloadUrlQuery(req.DocumentId, req.VariantName), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(result.Value, ct);
    }
}
