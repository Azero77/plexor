using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissionById;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using AlphaZero.Shared.Presentation.Extensions;
using FastEndpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AlphaZero.Modules.Assessments.Presentation.Endpoints.Submissions.GetById;

public record GetSubmissionByIdRequest
{
    public Guid SubmissionId { get; init; }
}

public class GetSubmissionByIdSummary : Summary<GetSubmissionByIdEndpoint>
{
    public GetSubmissionByIdSummary()
    {
        Summary = "Gets a submission detail";
        Description = "Returns submission detail for the owning student or staff with assessments:ViewSubmissions on the parent assessment. Correct choices are included only when status is Graded.";
        Response<SubmissionDetailDto>(200, "Submission retrieved successfully");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(401, "Unauthorized");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(403, "Forbidden (Cross-student or missing assessments:ViewSubmissions)");
        Response<Microsoft.AspNetCore.Mvc.ProblemDetails>(404, "Not found (Submission.NotFound)");
    }
}

public class GetSubmissionByIdEndpoint(AssessmentsModule module) : Endpoint<GetSubmissionByIdRequest, SubmissionDetailDto>
{
    public override void Configure()
    {
        Get("/assessments/submissions/{SubmissionId:guid}");
        Description(d => d.WithTags("Submissions"));
        Summary(new GetSubmissionByIdSummary());
    }

    public override async Task HandleAsync(GetSubmissionByIdRequest req, CancellationToken ct)
    {
        if (User.Identity?.IsAuthenticated != true)
        {
            await Send.UnauthorizedAsync(ct);
            return;
        }

        var tenantProvider = HttpContext.RequestServices.GetService<ITenantProvider>();
        var tenantId = tenantProvider?.GetTenant();
        if (tenantId is null || tenantId == Guid.Empty)
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        var result = await module.Send(new GetSubmissionByIdQuery(req.SubmissionId), ct);
        if (result.IsError)
        {
            await this.SendErrorResponseAsync(result.Errors, ct);
            return;
        }

        var detail = result.Value;
        var tenantUser = User.ToTenantUserDTO();
        var isOwner = tenantUser is not null && tenantUser.UserId == detail.StudentId;

        if (!isOwner && !await IsAuthorizedStaffAsync(tenantId.Value, detail.AssessmentId))
        {
            await Send.ForbiddenAsync(ct);
            return;
        }

        await Send.OkAsync(detail, ct);
    }

    private async Task<bool> IsAuthorizedStaffAsync(Guid tenantId, Guid assessmentId)
    {
        var configuration = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var env = HttpContext.RequestServices.GetService<IHostEnvironment>();
        if (env is not null
            && (env.IsDevelopment() || env.IsEnvironment("Testing"))
            && configuration.GetValue<bool>("Testing:BypassIAM"))
        {
            return true;
        }

        var authMethod = User.Claims.FirstOrDefault(c => c.Type == CustomClaimTypes.AuthMethod)?.Value ?? "Principal";
        var isTenantUser = string.Equals(authMethod, "TenantUser", StringComparison.OrdinalIgnoreCase);
        var actorId = isTenantUser
            ? (User.ToTenantUserDTO()?.UserId ?? Guid.Empty)
            : (User.ToPrincipalDTO()?.PrincipalId ?? Guid.Empty);
        if (actorId == Guid.Empty)
            return false;

        var resource = ResourceArn.ForAssessment(tenantId, assessmentId);
        var evaluator = HttpContext.RequestServices.GetRequiredService<IPolicyEvaluatorService>();
        var decision = await evaluator.Authorize(new AuthorizationContext
        {
            Id = actorId,
            TenantId = tenantId,
            AuthenticationMethod = isTenantUser ? "TenantUser" : "Principal",
            RequiredPermission = "assessments:ViewSubmissions",
            ResourceType = resource.Service,
            ResourcePath = resource.ResourcePath
        });

        return !decision.IsError;
    }
}
