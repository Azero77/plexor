using AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourse;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using MediatR;
using Microsoft.AspNetCore.Http;
using System.Text.Json;

namespace AlphaZero.Modules.Courses.Presentation.Courses.Get;

public record GetCourseRequest { public Guid Id { get; init; } }

public record CourseResponse(
    Guid Id,
    string Title,
    string? Description,
    Guid SubjectId,
    string Status,
    List<SectionResponse> Sections,
    string? RejectionReason = null,
    DateTime? RejectedOn = null);

public record SectionResponse(
    Guid Id,
    string Title,
    int Order,
    List<ItemResponse> Items);

public record ItemResponse(
    Guid Id,
    string Title,
    string Type,
    int Order,
    int BitIndex,
    List<ResourceResponse> Resources);

public record ResourceResponse(
    string Arn,
    string Type,
    int Order,
    JsonElement Metadata);

public class GetCourseSummary : Summary<GetCourseEndpoint>
{
    public GetCourseSummary()
    {
        Summary = "Retrieves a course by its ID";
        Description = "Returns the complete structure of a course, including all sections, lessons, and assessments.";
        Response<CourseResponse>(200, "Course structure retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing courses:View permission)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Course not found (Course.NotFound)");
    }
}

public class GetCourseEndpoint : Endpoint<GetCourseRequest, CourseResponse>
{
    private readonly CoursesModule _module;

    public GetCourseEndpoint(CoursesModule module)
    {
        _module = module;
    }

    public override void Configure()
    {
        Get("/courses/{Id}");
        this.AccessControl("courses:View", (req, tenantId) => ResourceArn.ForCourse(tenantId, req.Id));
        Description(d => d.WithTags("Courses"));
        Summary(new GetCourseSummary());
    }
    public override async Task HandleAsync(GetCourseRequest req, CancellationToken ct)
    {
        var query = new GetCourseQuery(req.Id);
        var result = await _module.Send(query, ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var course = result.Value;
        var response = new CourseResponse(
            course.Id,
            course.Title,
            course.Description,
            course.SubjectId,
            course.Status,
            course.Sections.OrderBy(s => s.Order).Select(s => new SectionResponse(
                s.Id,
                s.Title,
                s.Order,
                s.Items.OrderBy(i => i.Order).Select(i => new ItemResponse(
                    i.Id,
                    i.Title,
                    i.Type,
                    i.Order,
                    i.BitIndex,
                    i.Resources.OrderBy(r => r.Order).Select(r => new ResourceResponse(
                        r.Arn,
                        r.Type,
                        r.Order,
                        r.Metadata)).ToList())).ToList())).ToList(),
            course.RejectionReason,
            course.RejectedOn);

        await Send.OkAsync(response, ct);
    }
}
