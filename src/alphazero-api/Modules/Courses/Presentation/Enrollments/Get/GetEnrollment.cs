using AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetEnrollment;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;

namespace AlphaZero.Modules.Courses.Presentation.Enrollments.Get;

public record GetEnrollmentRequest { public Guid Id { get; init; } }

public record EnrollmentResponse(
    Guid Id,
    Guid StudentId,
    Guid CourseId,
    string Status,
    int CompletedItemsCount,
    int ActiveItemsCount,
    double CompletionPercentage,
    DateTime EnrolledOn,
    Guid TenantId,
    DateTime? LastStatusChangedOn = null,
    Guid? LastStatusChangedBy = null);

public class GetEnrollmentSummary : Summary<GetEnrollmentEndpoint>
{
    public GetEnrollmentSummary()
    {
        Summary = "Retrieves enrollment details";
        Description = "Returns the student enrollment details including completion percentage and status. Authorized for the owning TenantUser or staff holding enrollments:View on the parent course.";
        Response<EnrollmentResponse>(200, "Enrollment retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Missing ownership or enrollments:View permission on parent course)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Enrollment not found (Enrollment.NotFound)");
    }
}

public class GetEnrollmentEndpoint(CoursesModule module) : Endpoint<GetEnrollmentRequest, EnrollmentResponse>
{
    public override void Configure()
    {
        Get("/courses/enrollments/{Id}");
        Description(d => d.WithTags("Enrollment"));
        Summary(new GetEnrollmentSummary());
    }

    public override async Task HandleAsync(GetEnrollmentRequest req, CancellationToken ct)
    {
        var result = await module.Send(new GetEnrollmentQuery(req.Id), ct);

        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var enrollment = result.Value;
        var response = new EnrollmentResponse(
            enrollment.Id,
            enrollment.StudentId,
            enrollment.CourseId,
            enrollment.Status,
            enrollment.CompletedItemsCount,
            enrollment.ActiveItemsCount,
            enrollment.CompletionPercentage,
            enrollment.EnrolledOn,
            enrollment.TenantId,
            enrollment.LastStatusChangedOn,
            enrollment.LastStatusChangedBy);

        await Send.OkAsync(response, ct);
    }
}
