using AlphaZero.API.Shared;
using AlphaZero.Modules.VideoUploading.Application.Streaming.Queries;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Presentation.Extensions;
using ErrorOr;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AlphaZero.Modules.VideoUploading.Presentation.Features.Streaming;

public static class GetStreamingInfo
{
    public class Endpoint : IEndpoint
    {
        public void MapEndpoint(IEndpointRouteBuilder app)
        {
            app.MapGet("api/video/{videoId:guid}", Handler)
               .AddEndpointFilter(async (invocationContext, next) =>
               {
                   var failure = await TenantLifecyclePreprocessor.CheckAsync(
                       invocationContext.HttpContext,
                       invocationContext.HttpContext.RequestAborted,
                       checkExemptions: false);
                   if (failure is not null)
                   {
                       return failure.Value.Errors.ToMinimalResult();
                   }

                   return await next(invocationContext);
               })
               .WithTags("Video Streaming")
               .WithSummary("Gets streaming playback information for a video")
               .WithDescription("Retrieves the HLS/DASH manifest URL and DRM/encryption licensing information. Requires video:Stream permission or a valid playback ticket.")
               .Produces<StreamingInfoResponseDTO>(StatusCodes.Status200OK)
               .ProducesProblem(StatusCodes.Status401Unauthorized)
               .ProducesProblem(StatusCodes.Status403Forbidden)
               .ProducesProblem(StatusCodes.Status404NotFound);
        }

        private async Task<IResult> Handler(
            Guid videoId,
            [FromQuery(Name = "ticket")] string? queryTicket,
            [FromHeader(Name = "X-Playback-Ticket")] string? headerTicket,
            VideoUploadingModule module)
        {
            var ticket = !string.IsNullOrWhiteSpace(queryTicket) ? queryTicket : headerTicket;
            var result = await module.Send<GetStreaminInfoForVideoQuery, ErrorOr<StreamingInfoResponseDTO>>(
                new GetStreaminInfoForVideoQuery(videoId, ticket));

            return result.Match(res => Results.Ok(res),
                errors => errors.ToMinimalResult());
        }
    }
}
