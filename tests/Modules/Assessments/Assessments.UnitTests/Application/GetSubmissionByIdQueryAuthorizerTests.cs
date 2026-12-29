using AlphaZero.Modules.Assessments.Application.Submissions.Queries.GetSubmissionById;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using ErrorOr;
using NSubstitute;

namespace AlphaZero.Modules.Assessments.UnitTests.Application;

public sealed class GetSubmissionByIdQueryAuthorizerTests
{
    private static SubmissionDetailDto MakeDto(Guid tenantId, Guid assessmentId, Guid studentId) =>
        new(
            Id: Guid.NewGuid(),
            AssessmentId: assessmentId,
            StudentId: studentId,
            VersionNumber: 1,
            Status: "Graded",
            TotalScore: 10m,
            Passed: true,
            PassingScore: 5m,
            SubmittedAt: DateTime.UtcNow,
            Items: [],
            TenantId: tenantId);

    private static AuthorizationContext AuthenticatedContext(Guid userId, Guid tenantId, string authMethod = "TenantUser") =>
        authMethod == "TenantUser"
            ? new TenantUserAuthorizationContext
            {
                Id = userId,
                IdentityId = userId.ToString(),
                Name = "Test Student",
                TenantId = tenantId,
                AuthenticationMethod = authMethod
            }
            : new AuthorizationContext
            {
                Id = userId,
                TenantId = tenantId,
                AuthenticationMethod = authMethod
            };

    [Fact]
    public void GetResourceTenantId_ReturnsSubmissionTenantId()
    {
        var tenantId = Guid.NewGuid();
        var dto = MakeDto(tenantId, Guid.NewGuid(), Guid.NewGuid());
        IQueryAuthorizer<GetSubmissionByIdQuery, SubmissionDetailDto> authorizer = new GetSubmissionByIdQueryAuthorizer();

        authorizer.GetResourceTenantId(dto).Should().Be(tenantId);
    }

    [Fact]
    public void PreAndPostReadRequirements_UseTypedViewSubmissionsPermission()
    {
        var tenantId = Guid.NewGuid();
        var assessmentId = Guid.NewGuid();
        var dto = MakeDto(tenantId, assessmentId, Guid.NewGuid());
        var context = AuthenticatedContext(Guid.NewGuid(), tenantId, "Principal");
        var authorizer = new GetSubmissionByIdQueryAuthorizer();

        var pre = authorizer.GetPreReadRequirement(new GetSubmissionByIdQuery(dto.Id), context);
        var post = authorizer.GetPostReadStaffRequirement(dto, context);

        pre.Should().NotBeNull();
        pre!.Value.Permission.Should().Be(Permissions.Assessments.ViewSubmissions.Name);
        pre.Value.Resource.Should().Be(ResourceArn.ForServiceRoot("assessment", tenantId));

        post.Should().NotBeNull();
        post!.Value.Permission.Should().Be(Permissions.Assessments.ViewSubmissions.Name);
        post.Value.Resource.Should().Be(ResourceArn.ForAssessment(tenantId, assessmentId));
    }

    [Fact]
    public async Task CrossTenantSubmission_IsRejectedByQueryAuthorizationBehavior_EvenWhenOwnerMatches()
    {
        var callerTenantId = Guid.NewGuid();
        var resourceTenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var dto = MakeDto(resourceTenantId, Guid.NewGuid(), studentId);

        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(AuthenticatedContext(studentId, callerTenantId));
        var preReadArn = ResourceArn.ForServiceRoot("assessment", callerTenantId);
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Is<AuthorizationContext>(c => c.ResourcePath == preReadArn.ResourcePath))
            .Returns(Error.Forbidden("Access.Denied", "nope"));
        pe.Authorize(Arg.Is<AuthorizationContext>(c => c.ResourcePath != preReadArn.ResourcePath))
            .Returns(Result.Success);

        var behavior = new QueryAuthorizationBehavior<GetSubmissionByIdQuery, SubmissionDetailDto>(
            [new GetSubmissionByIdQueryAuthorizer()],
            cp,
            pe);

        var result = await behavior.Handle(
            new GetSubmissionByIdQuery(dto.Id),
            _ => Task.FromResult<ErrorOr<SubmissionDetailDto>>(dto),
            CancellationToken.None);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Forbidden);
    }

    [Fact]
    public async Task SameTenantOwningStudent_IsAllowed()
    {
        var tenantId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var dto = MakeDto(tenantId, Guid.NewGuid(), studentId);

        var cp = Substitute.For<IAuthorizationContextProvider>();
        cp.Get(Arg.Any<CancellationToken>()).Returns(AuthenticatedContext(studentId, tenantId));
        var pe = Substitute.For<IPolicyEvaluatorService>();
        pe.Authorize(Arg.Any<AuthorizationContext>()).Returns(Error.Forbidden("Access.Denied", "nope"));

        var behavior = new QueryAuthorizationBehavior<GetSubmissionByIdQuery, SubmissionDetailDto>(
            [new GetSubmissionByIdQueryAuthorizer()],
            cp,
            pe);

        var result = await behavior.Handle(
            new GetSubmissionByIdQuery(dto.Id),
            _ => Task.FromResult<ErrorOr<SubmissionDetailDto>>(dto),
            CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.Should().Be(dto);
    }
}
