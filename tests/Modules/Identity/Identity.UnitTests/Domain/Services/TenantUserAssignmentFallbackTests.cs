using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Domain.Services;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Infrastructure.Repositories;
using AlphaZero.Shared.Authorization;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Domain.Services;

public class TenantUserAssignmentFallbackTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly Guid _otherTenantId = Guid.NewGuid();
    private readonly AppDbContext _dbContext;
    private readonly PrincipalRepository _principalRepository;
    private readonly TenantUserPrincipalAssignmentRepository _assignmentRepository;
    private readonly PolicyEvaluatorService _evaluator;

    public TenantUserAssignmentFallbackTests()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(_tenantId);

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"identity-fallback-{Guid.NewGuid()}")
            .Options;

        _dbContext = new TestIdentityDbContext(options, tenantProvider);
        _principalRepository = new PrincipalRepository(_dbContext);
        _assignmentRepository = new TenantUserPrincipalAssignmentRepository(_dbContext, _principalRepository);

        var conditionEvaluator = new ConditionEvaluatorService(
            Substitute.For<IConditionRepository>(),
            Enumerable.Empty<IOperationEvaluator>());
        var evaluationEngine = new PolicyEvaluationEngine(conditionEvaluator);
        _evaluator = new PolicyEvaluatorService([
            new TenantUserAuthorizationStrategy(_assignmentRepository, evaluationEngine)
        ]);
    }

    public void Dispose() => _dbContext.Dispose();

    private static Principal CreateStudentRole(Guid tenantId)
    {
        var role = Principal.Create(Guid.NewGuid(), $"student-{Guid.NewGuid():N}"[..16], "", "Student", PrincipalType.Role, null, tenantId).Value;
        role.AddPolicy(new ManagedPolicy(Guid.NewGuid(), "StudentAccess",
        [
            ManagedPolicyStatement.Create("AllowStudentBase",
            [
                "courses:Enroll",
                "assessments:Submit",
                "subjects:List",
                "subjects:View"
            ], true).Value
        ]));
        return role;
    }

    [Theory]
    [InlineData("submission", "root", "assessments:Submit", true)]
    [InlineData("submission", "submission/11111111-1111-1111-1111-111111111111", "assessments:Submit", true)]
    [InlineData("assessment", "assessment/22222222-2222-2222-2222-222222222222", "assessments:ViewSubmissions", false)]
    [InlineData("course", "course/33333333-3333-3333-3333-333333333333", "courses:View", false)]
    [InlineData("tenant", "root", "tenants:Manage", false)]
    public async Task Authorize_TenantRootStudentAccess_HonorsPolicyActionsStrictly(
        string service,
        string path,
        string permission,
        bool expectedAllowed)
    {
        var user = TenantUser.Create(_tenantId, $"sub-{Guid.NewGuid():N}", "Student").Value;
        var role = CreateStudentRole(_tenantId);
        var assignment = TenantUserPrincipalAssignment.Create(
            _tenantId,
            user,
            role,
            ResourceArn.ForTenant(_tenantId).Value,
            DateTime.UtcNow).Value;

        var repo = Substitute.For<ITenantUserPrincipalAssignmentRepository>();
        repo.GetActiveAssignment(user.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TenantUserPrincipalAssignment?>(assignment));

        var conditionEvaluator = new ConditionEvaluatorService(
            Substitute.For<IConditionRepository>(),
            Enumerable.Empty<IOperationEvaluator>());
        var evaluator = new PolicyEvaluatorService([
            new TenantUserAuthorizationStrategy(repo, new PolicyEvaluationEngine(conditionEvaluator))
        ]);

        var result = await evaluator.Authorize(new AuthorizationContext
        {
            Id = user.Id,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString(),
            RequiredPermission = permission,
            ResourceType = service,
            ResourcePath = path
        });

        result.IsError.Should().Be(!expectedAllowed);
    }

    [Fact]
    public async Task Authorize_TenantRootFallback_ExplicitDenyWinsOverAllow()
    {
        var user = TenantUser.Create(_tenantId, $"sub-{Guid.NewGuid():N}", "Student").Value;
        var role = Principal.Create(Guid.NewGuid(), "student-deny", "", "Student", PrincipalType.Role, null, _tenantId).Value;
        role.AddPolicy(new ManagedPolicy(Guid.NewGuid(), "AllowAndDeny",
        [
            ManagedPolicyStatement.Create("AllowSubmit", ["assessments:Submit"], true).Value,
            ManagedPolicyStatement.Create("DenySubmit", ["assessments:Submit"], false).Value
        ]));

        var assignment = TenantUserPrincipalAssignment.Create(
            _tenantId,
            user,
            role,
            ResourceArn.ForTenant(_tenantId).Value,
            DateTime.UtcNow).Value;

        var repo = Substitute.For<ITenantUserPrincipalAssignmentRepository>();
        repo.GetActiveAssignment(user.Id, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<TenantUserPrincipalAssignment?>(assignment));

        var conditionEvaluator = new ConditionEvaluatorService(
            Substitute.For<IConditionRepository>(),
            Enumerable.Empty<IOperationEvaluator>());
        var evaluator = new PolicyEvaluatorService([
            new TenantUserAuthorizationStrategy(repo, new PolicyEvaluationEngine(conditionEvaluator))
        ]);

        var result = await evaluator.Authorize(new AuthorizationContext
        {
            Id = user.Id,
            TenantId = _tenantId,
            AuthenticationMethod = AuthenticationMethod.TenantUser.ToString(),
            RequiredPermission = "assessments:Submit",
            ResourceType = "submission",
            ResourcePath = "root"
        });

        result.IsError.Should().BeTrue();
        result.FirstError.Code.Should().Be("Access.ExplicitDeny");
    }

    [Fact]
    public async Task SelectActiveAssignment_DeniesCrossTenant_Global_EmptyTenant_AndMalformedRows()
    {
        var user = TenantUser.Create(_tenantId, "sub-cross", "Student").Value;
        var role = CreateStudentRole(_tenantId);
        var now = DateTime.UtcNow;

        var validTenantAssignment = TenantUserPrincipalAssignment.Create(
            _tenantId, user, role, ResourceArn.ForTenant(_tenantId).Value, now).Value;
        var emptyTenantAssignment = TenantUserPrincipalAssignment.Create(
            Guid.Empty, user, role, ResourceArn.ForTenant(_tenantId).Value, now).Value;
        var malformedAssignment = TenantUserPrincipalAssignment.Create(
            _tenantId, user, role, ResourceArn.ForTenant(_otherTenantId).Value, now).Value;

        _dbContext.TenantUsers.Add(user);
        _principalRepository.Add(role);
        _assignmentRepository.Add(validTenantAssignment);
        await _dbContext.SaveChangesAsync();

        // Cross-tenant target ARN denied
        (await _assignmentRepository.GetActiveAssignment(
            user.Id,
            ResourceArn.ForServiceRoot("submission", _otherTenantId).Value)).Should().BeNull();

        // Global / platform target ARN denied
        (await _assignmentRepository.GetActiveAssignment(
            user.Id,
            ResourceArn.AppUrn.Value)).Should().BeNull();

        // Same-tenant target ARN allowed
        (await _assignmentRepository.GetActiveAssignment(
            user.Id,
            ResourceArn.ForServiceRoot("submission", _tenantId).Value))!.Id.Should().Be(validTenantAssignment.Id);

        // Shared selector (used by both repositories) rejects empty TenantId and malformed Resource.TenantIdString != TenantId
        TenantUserPrincipalAssignmentRepository.SelectActiveAssignment(
            [emptyTenantAssignment],
            ResourceArn.ForServiceRoot("submission", _tenantId).Value).Should().BeNull();

        TenantUserPrincipalAssignmentRepository.SelectActiveAssignment(
            [malformedAssignment],
            ResourceArn.ForServiceRoot("submission", _tenantId).Value).Should().BeNull();
    }

    [Fact]
    public void SelectActiveAssignment_PrefersResourceSpecificOverNewerTenantRoot()
    {
        var user = TenantUser.Create(_tenantId, "sub-order", "Student").Value;
        var courseRole = Principal.Create(Guid.NewGuid(), "course-role", "", "Course", PrincipalType.Role, null, _tenantId).Value;
        var studentRole = CreateStudentRole(_tenantId);
        var courseId = Guid.NewGuid();
        var courseArn = ResourceArn.ForCourse(_tenantId, courseId).Value;

        var olderCourseAssignment = TenantUserPrincipalAssignment.Create(
            _tenantId, user, courseRole, courseArn, DateTime.UtcNow.AddHours(-1)).Value;
        var newerTenantAssignment = TenantUserPrincipalAssignment.Create(
            _tenantId, user, studentRole, ResourceArn.ForTenant(_tenantId).Value, DateTime.UtcNow).Value;

        var selectedForCourse = TenantUserPrincipalAssignmentRepository.SelectActiveAssignment(
            [olderCourseAssignment, newerTenantAssignment],
            courseArn);
        selectedForCourse.Should().NotBeNull();
        selectedForCourse!.Id.Should().Be(olderCourseAssignment.Id);

        var selectedForSubmission = TenantUserPrincipalAssignmentRepository.SelectActiveAssignment(
            [olderCourseAssignment, newerTenantAssignment],
            ResourceArn.ForServiceRoot("submission", _tenantId).Value);
        selectedForSubmission.Should().NotBeNull();
        selectedForSubmission!.Id.Should().Be(newerTenantAssignment.Id);
    }

    private sealed class TestIdentityDbContext(DbContextOptions<AppDbContext> options, ITenantProvider tenantProvider)
        : AppDbContext(options, tenantProvider)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<AlphaZero.Modules.Identity.Infrastructure.Models.ConditionDefinition>()
                .Ignore(c => c.InnerCondition);
            modelBuilder.Entity<ManagedPolicy>().Ignore(m => m.Statements);
        }
    }
}
