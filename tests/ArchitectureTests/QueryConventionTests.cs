using System.Reflection;
using AlphaZero.Modules.Tenants.Application;
using AlphaZero.Modules.Tenants.Application.Queries;
using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Application;
using AlphaZero.Shared.Infrastructure.Repositores;
using ErrorOr;
using FluentAssertions;
using MediatR;
using NetArchTest.Rules;
using Xunit;

namespace AlphaZero.ArchitectureTests;

public class QueryConventionTests
{
    private static readonly string[] ModuleNames =
    [
        "Assessments",
        "Courses",
        "Documents",
        "Identity",
        "Library",
        "Payments",
        "Tenants",
        "VideoUploading",
    ];

    private static readonly string[] ForbiddenDomainDependencies =
    [
        "AlphaZero.Shared.Infrastructure",
        .. ModuleNames.SelectMany(m => new[]
        {
            $"AlphaZero.Modules.{m}.Application",
            $"AlphaZero.Modules.{m}.Infrastructure",
        }),
    ];

    private static readonly Assembly[] ApplicationAssemblies =
    [
        typeof(AlphaZero.Modules.VideoUploading.Application.IVideoUploadingApplicationMarker).Assembly,
        typeof(AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourse.GetCourseQuery).Assembly,
        typeof(AlphaZero.Modules.Assessments.Application.IAssessmentsApplicationMarker).Assembly,
        typeof(AlphaZero.Modules.Library.Application.Libraries.Queries.ListLibraries.ListLibrariesQuery).Assembly,
        typeof(AlphaZero.Modules.Tenants.Application.Tenants.Queries.ListTenants.ListTenantsQuery).Assembly,
        typeof(AlphaZero.Modules.Payments.Application.IPaymentsModule).Assembly,
        typeof(AlphaZero.Modules.Identity.Application.IIdentityModule).Assembly,
        typeof(AlphaZero.Modules.Documents.Application.IDocumentsApplicationMarker).Assembly,
    ];

    private static readonly Assembly[] DomainAssemblies =
    [
        typeof(AlphaZero.Modules.VideoUploading.Domain.Models.VideoSecret).Assembly,
        typeof(AlphaZero.Modules.Courses.Domain.Aggregates.Courses.Course).Assembly,
        typeof(AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions.AssessmentSubmission).Assembly,
        typeof(AlphaZero.Modules.Library.Domain.Library).Assembly,
        typeof(AlphaZero.Modules.Tenants.Domain.Tenant).Assembly,
        typeof(AlphaZero.Modules.Payments.Domain.Ledger.LedgerPosting).Assembly,
        typeof(AlphaZero.Modules.Identity.Domain.Models.TenantUser).Assembly,
        typeof(AlphaZero.Modules.Documents.Domain.Models.Document).Assembly,
    ];

    // Pre-existing non-Tenants drift uncovered when Domain isolation rules were tightened (#91).
    // Keep strictly scoped as follow-ups; Tenants must remain zero-entry.
    private static readonly HashSet<string> PreExistingDomainIsolationDrift = new(StringComparer.Ordinal)
    {
        // Courses.Domain (9)
        "AlphaZero.Modules.Courses.Domain.Services.EnrollmentStatusTransitionService",
        "AlphaZero.Modules.Courses.Domain.Audits.EnrollmentAuditEntry",
        "AlphaZero.Modules.Courses.Domain.Aggregates.Subject.Subject",
        "AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments.Enrollment",
        "AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments.FailedProvisioningRecord",
        "AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments.IEnrollmentRepository",
        "AlphaZero.Modules.Courses.Domain.Aggregates.Courses.Course",
        "AlphaZero.Modules.Courses.Domain.Aggregates.Courses.CourseAsset",
        "AlphaZero.Modules.Courses.Domain.Aggregates.Courses.CourseOverview",
        // Assessments.Domain (3)
        "AlphaZero.Modules.Assessments.Domain.Aggregates.Submissions.AssessmentSubmission",
        "AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Assessment",
        "AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.AssessmentVersion",
        // Identity.Domain (2)
        "AlphaZero.Modules.Identity.Domain.Repositories.IManagedPolicyRepository",
        "AlphaZero.Modules.Identity.Domain.Repositories.ITenantUserPrincipalAssignmentRepository",
        // Library.Domain (2)
        "AlphaZero.Modules.Library.Domain.IAccessCodeRepository",
        "AlphaZero.Modules.Library.Domain.ILibraryRepository",
        // Documents.Domain (1)
        "AlphaZero.Modules.Documents.Domain.Repositories.IDocumentRepository",
    };

    // Pre-existing non-Tenants handler drift uncovered when *Repository / *QueryService checks were tightened (#91).
    private static readonly HashSet<string> PreExistingCommandHandlerQueryServiceDrift = new(StringComparer.Ordinal)
    {
        "AlphaZero.Modules.Courses.Application.Courses.Commands.Playback.IssuePlaybackTicketCommandHandler -> ICourseResourceQueryService",
    };

    private static readonly HashSet<string> PreExistingQueryHandlerRepositoryDrift = new(StringComparer.Ordinal)
    {
        // VideoUploading (4)
        "AlphaZero.Modules.VideoUploading.Application.Queries.ListVideos.ListVideosQueryHandler -> IVideoRepository",
        "AlphaZero.Modules.VideoUploading.Application.Queries.GetVideoState.GetVideoStateQueryHandler -> IVideoStateRepository",
        "AlphaZero.Modules.VideoUploading.Application.Queries.GetVideo.GetVideoQueryHandler -> IVideoRepository",
        "AlphaZero.Modules.VideoUploading.Application.Commands.CreatePlaybackSession.CreatePlaybackSessionQueryHandler -> IVideoRepository",
        // Courses (1)
        "AlphaZero.Modules.Courses.Application.Enrollments.Queries.GetAccessCodesProvisioningState.GetAccessCodesProvisioningStateQueryHandler -> IFailedProvisioningRecordRepository",
        // Identity (3)
        "AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalsByResource.GetPrincipalsByResourceQueryHandler -> IPrincipalRepository",
        "AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalPolicies.GetPrincipalPoliciesQueryHandler -> IPrincipalRepository",
        "AlphaZero.Modules.Identity.Application.Principals.Queries.GetPrincipalById.GetPrincipalByIdQueryHandler -> IPrincipalRepository",
        // Documents (3)
        "AlphaZero.Modules.Documents.Application.Queries.ListDocuments.ListDocumentsQueryHandler -> IDocumentRepository",
        "AlphaZero.Modules.Documents.Application.Queries.GetDocumentDownloadUrl.GetDocumentDownloadUrlQueryHandler -> IDocumentRepository",
        "AlphaZero.Modules.Documents.Application.Queries.GetDocument.GetDocumentQueryHandler -> IDocumentRepository",
    };

    public static TheoryData<string> DomainAssemblyNames => new()
    {
        "AlphaZero.Modules.VideoUploading.Domain",
        "AlphaZero.Modules.Courses.Domain",
        "AlphaZero.Modules.Assessments.Domain",
        "AlphaZero.Modules.Library.Domain",
        "AlphaZero.Modules.Tenants.Domain",
        "AlphaZero.Modules.Payments.Domain",
        "AlphaZero.Modules.Identity.Domain",
        "AlphaZero.Modules.Documents.Domain",
    };

    [Theory]
    [MemberData(nameof(DomainAssemblyNames))]
    public void DomainLayer_ShouldNot_ReferenceApplicationOrInfrastructure(string assemblyName)
    {
        var assembly = DomainAssemblies.Single(a => a.GetName().Name == assemblyName);
        var result = CheckDomainIsolation(assembly);
        var unexpectedViolations = (result.FailingTypeNames ?? [])
            .Where(name => !PreExistingDomainIsolationDrift.Contains(name))
            .ToList();

        unexpectedViolations.Should().BeEmpty(
            $"Domain layer in {assemblyName} must not introduce new references to Application, Infrastructure, or AlphaZero.Shared.Infrastructure namespaces.");
    }

    [Fact]
    public void CommandHandlers_ShouldNot_ReferenceQueryServices()
    {
        var unexpectedViolations = ApplicationAssemblies
            .SelectMany(a => FindHandlerDependencyViolations(a, "CommandHandler", IsQueryServiceInterface))
            .Where(v => !PreExistingCommandHandlerQueryServiceDrift.Contains(v))
            .ToList();

        unexpectedViolations.Should().BeEmpty(
            $"Command handlers must not introduce new references to *QueryService interfaces. Found:\n{string.Join("\n", unexpectedViolations)}");
    }

    [Fact]
    public void QueryHandlers_ShouldNot_ReferenceRepositories()
    {
        var unexpectedViolations = ApplicationAssemblies
            .SelectMany(a => FindHandlerDependencyViolations(a, "QueryHandler", IsRepositoryInterface))
            .Where(v => !PreExistingQueryHandlerRepositoryDrift.Contains(v))
            .ToList();

        unexpectedViolations.Should().BeEmpty(
            $"Query handlers must not introduce new references to *Repository interfaces. Found:\n{string.Join("\n", unexpectedViolations)}");
    }

    [Fact]
    public void Tenants_DomainAndHandlers_ShouldSatisfyTightenedRules()
    {
        CheckDomainIsolation(typeof(Tenant).Assembly).IsSuccessful.Should().BeTrue();
        FindHandlerDependencyViolations(typeof(ITenantsModule).Assembly, "CommandHandler", IsQueryServiceInterface)
            .Should().BeEmpty();
        FindHandlerDependencyViolations(typeof(ITenantsModule).Assembly, "QueryHandler", IsRepositoryInterface)
            .Should().BeEmpty();
    }

    [Fact]
    public void TightenedRules_ShouldCatchInjectedViolations()
    {
        var queryViolations = FindHandlerDependencyViolationsForTypes(
            [typeof(FakeRepositoryInQueryHandler), typeof(FakeGenericRepositoryInQueryHandler)],
            "QueryHandler",
            IsRepositoryInterface);
        queryViolations.Should().Contain(v => v.Contains(nameof(FakeRepositoryInQueryHandler)) && v.Contains(nameof(ITenantRepository)));
        queryViolations.Should().Contain(v => v.Contains(nameof(FakeGenericRepositoryInQueryHandler)) && v.Contains("IRepository"));

        var commandViolations = FindHandlerDependencyViolationsForTypes(
            [typeof(FakeQueryServiceInCommandHandler)],
            "CommandHandler",
            IsQueryServiceInterface);
        commandViolations.Should().Contain(v => v.Contains(nameof(FakeQueryServiceInCommandHandler)) && v.Contains(nameof(ITenantQueryService)));

        var domainSharedInfraResult = CheckDomainIsolation(
            Types.InAssembly(typeof(QueryConventionTests).Assembly)
                .That()
                .HaveName(nameof(FakeDomainReferencingSharedInfra))
                .ShouldNot());
        domainSharedInfraResult.IsSuccessful.Should().BeFalse();
        domainSharedInfraResult.FailingTypeNames.Should().Contain(
            n => n.Contains(nameof(FakeDomainReferencingSharedInfra), StringComparison.Ordinal));

        var domainAppResult = CheckDomainIsolation(
            Types.InAssembly(typeof(QueryConventionTests).Assembly)
                .That()
                .HaveName(nameof(FakeDomainReferencingModuleApplication))
                .ShouldNot());
        domainAppResult.IsSuccessful.Should().BeFalse();
        domainAppResult.FailingTypeNames.Should().Contain(
            n => n.Contains(nameof(FakeDomainReferencingModuleApplication), StringComparison.Ordinal));
    }

    private static TestResult CheckDomainIsolation(Assembly assembly) =>
        CheckDomainIsolation(Types.InAssembly(assembly).ShouldNot());

    private static TestResult CheckDomainIsolation(Conditions conditionList)
    {
        var rule = conditionList.HaveDependencyOn(ForbiddenDomainDependencies[0]);
        for (var i = 1; i < ForbiddenDomainDependencies.Length; i++)
        {
            rule = rule.Or().HaveDependencyOn(ForbiddenDomainDependencies[i]);
        }

        return rule.GetResult();
    }

    private static IReadOnlyList<string> FindHandlerDependencyViolations(
        Assembly assembly,
        string handlerSuffix,
        Func<Type, bool> isForbiddenDependency) =>
        FindHandlerDependencyViolationsForTypes(assembly.GetTypes(), handlerSuffix, isForbiddenDependency);

    private static IReadOnlyList<string> FindHandlerDependencyViolationsForTypes(
        IEnumerable<Type> types,
        string handlerSuffix,
        Func<Type, bool> isForbiddenDependency)
    {
        var violations = new List<string>();

        foreach (var type in types)
        {
            if (type.IsInterface || type.IsAbstract || !type.Name.EndsWith(handlerSuffix, StringComparison.Ordinal))
                continue;

            if (!ImplementsRequestHandler(type))
                continue;

            var referencedTypes = CollectReferencedTypes(type);
            foreach (var dep in referencedTypes.Where(isForbiddenDependency))
            {
                violations.Add($"{type.FullName} -> {dep.Name}");
            }
        }

        return violations;
    }

    private static bool ImplementsRequestHandler(Type type) =>
        type.GetInterfaces().Any(i =>
            i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequestHandler<,>));

    private static bool IsRepositoryInterface(Type type)
    {
        if (!type.IsInterface)
            return false;

        var name = StripGenericArity(type.Name);
        return name.EndsWith("Repository", StringComparison.Ordinal);
    }

    private static bool IsQueryServiceInterface(Type type)
    {
        if (!type.IsInterface)
            return false;

        var name = StripGenericArity(type.Name);
        return name.EndsWith("QueryService", StringComparison.Ordinal);
    }

    private static string StripGenericArity(string name)
    {
        var idx = name.IndexOf('`');
        return idx >= 0 ? name[..idx] : name;
    }

    private static IEnumerable<Type> CollectReferencedTypes(Type type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var seen = new HashSet<Type>();

        void AddRecursive(Type? candidate)
        {
            if (candidate is null || !seen.Add(candidate))
                return;

            if (candidate.IsGenericType)
            {
                foreach (var arg in candidate.GetGenericArguments())
                {
                    AddRecursive(arg);
                }
            }

            if (candidate.IsArray || candidate.IsByRef)
            {
                AddRecursive(candidate.GetElementType());
            }
        }

        foreach (var ctor in type.GetConstructors(flags))
        {
            foreach (var param in ctor.GetParameters())
            {
                AddRecursive(param.ParameterType);
            }
        }

        foreach (var field in type.GetFields(flags))
        {
            AddRecursive(field.FieldType);
        }

        foreach (var prop in type.GetProperties(flags))
        {
            AddRecursive(prop.PropertyType);
        }

        return seen;
    }

    private sealed record FakeQuery : IRequest<string>;
    private sealed record FakeCommand : ICommand<string>;

    private sealed class FakeRepositoryInQueryHandler(ITenantRepository repository) : IRequestHandler<FakeQuery, string>
    {
        public Task<string> Handle(FakeQuery request, CancellationToken cancellationToken) =>
            Task.FromResult(repository.ToString() ?? string.Empty);
    }

    private sealed class FakeGenericRepositoryInQueryHandler(IRepository<Tenant> repository) : IRequestHandler<FakeQuery, string>
    {
        public Task<string> Handle(FakeQuery request, CancellationToken cancellationToken) =>
            Task.FromResult(repository.ToString() ?? string.Empty);
    }

    private sealed class FakeQueryServiceInCommandHandler(ITenantQueryService queryService) : IRequestHandler<FakeCommand, ErrorOr<string>>
    {
        public Task<ErrorOr<string>> Handle(FakeCommand request, CancellationToken cancellationToken) =>
            Task.FromResult<ErrorOr<string>>(queryService.ToString() ?? string.Empty);
    }

    private sealed class FakeDomainReferencingSharedInfra
    {
        public IRepository<Tenant>? Repository { get; init; }
    }

    private sealed class FakeDomainReferencingModuleApplication
    {
        public ITenantRepository? TenantRepository { get; init; }
    }
}
