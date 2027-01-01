using AlphaZero.API.Shared;
using AlphaZero.Modules.Documents.Application.Commands.DeleteDocument;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AlphaZero.Modules.Documents.Presentation.Endpoints;

public static class DeleteDocument
{
    public class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app)
        {
            app.MapDelete("api/documents/{id:guid}", Handler)
                .WithTags("Documents")
                .RequireAuthorization()
                .WithSummary("Soft-deletes a document")
                .Produces(StatusCodes.Status204NoContent)
                .ProducesProblem(StatusCodes.Status404NotFound)
                .ProducesProblem(StatusCodes.Status401Unauthorized)
                .ProducesProblem(StatusCodes.Status403Forbidden)
                .ProducesProblem(StatusCodes.Status409Conflict)
                .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        }

        private async Task<IResult> Handler(Guid id, DocumentsModule module, HttpContext context)
        {
            var contextArn = context.Request.Headers[DocumentContextualAuth.ContextHeaderName].FirstOrDefault();
            var authFailure = await DocumentContextualAuth.AuthorizeAsync(
                context,
                Permissions.Documents.Delete.Name,
                tenantId => ResourceArn.ForDocument(tenantId, id),
                contextArn,
                isMutating: true);
            if (authFailure is not null)
                return authFailure;

            var command = new DeleteDocumentCommand(id);
            var response = await module.Send<DeleteDocumentCommand, ErrorOr<Success>>(command);

            return response.Match(
                _ => Results.NoContent(),
                errors => errors.ToMinimalResult());
        }
    }
}
