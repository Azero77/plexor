using AlphaZero.Modules.Courses.Application.Courses.Commands.Assets;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Courses.Pool;

public record RegisterPoolAssetRequest
{
    public Guid CourseId { get; init; }
    public string ResourceArn { get; init; } = default!;
}

public record RegisterPoolAssetResponse(Guid AssetId);

public class RegisterPoolAssetSummary : Summary<RegisterPoolAssetEndpoint>
{
    public RegisterPoolAssetSummary()
    {
        Summary = "Registers an existing tenant resource into the course asset pool";
        Description = "Attaches an existing Video, Document, or Assessment owned by the same tenant to the course pool without re-uploading. Idempotent on (TenantId, CourseId, ResourceArn).";
        Response<RegisterPoolAssetResponse>(200, "Asset registered (or already present) in the course pool");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(400, "Validation failure");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing courses:Edit permission or cross-tenant ARN)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Course or underlying resource not found");
    }
}

public class RegisterPoolAssetEndpoint : Endpoint<RegisterPoolAssetRequest, RegisterPoolAssetResponse>
{
    private readonly CoursesModule _module;

    public RegisterPoolAssetEndpoint(CoursesModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Post("/courses/{CourseId}/pool");
        this.AccessControl("courses:Edit", (req, tenantId) => ResourceArn.ForCourse(tenantId, req.CourseId));
        Description(d => d.WithTags("Courses"));
        Summary(new RegisterPoolAssetSummary());
    }

    public override async Task HandleAsync(RegisterPoolAssetRequest req, CancellationToken ct)
    {
        var command = new RegisterCoursePoolAssetCommand(req.CourseId, req.ResourceArn);
        var result = await _module.Send(command, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        await Send.OkAsync(new RegisterPoolAssetResponse(result.Value), ct);
    }
}
