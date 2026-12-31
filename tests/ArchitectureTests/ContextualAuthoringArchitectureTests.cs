using System.Reflection;
using AlphaZero.Shared.Authorization;
using FluentAssertions;
using NetArchTest.Rules;

namespace AlphaZero.ArchitectureTests;

public class ContextualAuthoringArchitectureTests
{
    private static readonly string[] AuthoringModules =
    [
        "VideoUploading",
        "Documents",
        "Assessments"
    ];

    private static readonly string[] ForbiddenCoursesLayers =
    [
        "AlphaZero.Modules.Courses.Domain",
        "AlphaZero.Modules.Courses.Application",
        "AlphaZero.Modules.Courses.Infrastructure",
        "AlphaZero.Modules.Courses.Presentation"
    ];

    private static readonly string[] ForbiddenCoursesProjectPaths =
    [
        "Courses/Domain/Domain.csproj",
        "Courses/Application/Application.csproj",
        "Courses/Infrastructure/Infrastructure.csproj",
        "Courses/Presentation/Presentation.csproj"
    ];

    private static readonly string[] RemovedResolverTokens =
    [
        "IArnResolver",
        "CourseArnResolver"
    ];

    [Fact]
    public void AuthoringModules_DomainAndApplication_MustNotReferenceCourses()
    {
        Assembly[] assemblies =
        [
            typeof(AlphaZero.Modules.VideoUploading.Domain.Models.Video).Assembly,
            typeof(AlphaZero.Modules.VideoUploading.Application.IVideoUploadingApplicationMarker).Assembly,
            typeof(AlphaZero.Modules.Documents.Domain.Models.Document).Assembly,
            typeof(AlphaZero.Modules.Documents.Application.IDocumentsApplicationMarker).Assembly,
            typeof(AlphaZero.Modules.Assessments.Domain.Aggregates.Assessments.Assessment).Assembly,
            typeof(AlphaZero.Modules.Assessments.Application.IAssessmentsApplicationMarker).Assembly
        ];

        foreach (var assembly in assemblies)
        {
            var result = Types.InAssembly(assembly)
                .ShouldNot()
                .HaveDependencyOn("AlphaZero.Modules.Courses")
                .GetResult();

            result.IsSuccessful.Should().BeTrue(
                $"{assembly.GetName().Name} must not depend on Courses (ADR-0022).");
        }
    }

    [Fact]
    public void AuthoringModules_SourceAndProjects_MustNotReferenceCoursesLayers()
    {
        var repoRoot = FindRepoRoot();
        var violations = new List<string>();

        foreach (var module in AuthoringModules)
        {
            var moduleDir = Path.Combine(repoRoot, "src", "alphazero-api", "Modules", module);
            Directory.Exists(moduleDir).Should().BeTrue($"Module directory should exist: {moduleDir}");

            foreach (var file in Directory.EnumerateFiles(moduleDir, "*.*", SearchOption.AllDirectories))
            {
                if (IsBuildArtifact(file))
                {
                    continue;
                }

                var ext = Path.GetExtension(file);
                if (!ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
                    !ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var content = File.ReadAllText(file);
                var relative = Path.GetRelativePath(repoRoot, file);

                if (ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    var normalized = content.Replace('\\', '/');
                    foreach (var forbiddenPath in ForbiddenCoursesProjectPaths)
                    {
                        if (normalized.Contains(forbiddenPath, StringComparison.OrdinalIgnoreCase))
                        {
                            violations.Add($"{relative} references '{forbiddenPath}'");
                        }
                    }
                }
                else
                {
                    foreach (var forbiddenNamespace in ForbiddenCoursesLayers)
                    {
                        if (content.Contains(forbiddenNamespace, StringComparison.Ordinal))
                        {
                            violations.Add($"{relative} references '{forbiddenNamespace}'");
                        }
                    }
                }
            }
        }

        violations.Should().BeEmpty(
            "VideoUploading, Documents, and Assessments must stay decoupled from Courses layers (ADR-0022).");
    }

    [Fact]
    public void SourceAndSharedAssemblies_MustNotContainRemovedArnResolverStub()
    {
        var repoRoot = FindRepoRoot();
        var srcDir = Path.Combine(repoRoot, "src");
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            if (IsBuildArtifact(file))
            {
                continue;
            }

            var content = File.ReadAllText(file);
            foreach (var token in RemovedResolverTokens)
            {
                if (content.Contains(token, StringComparison.Ordinal))
                {
                    violations.Add($"{Path.GetRelativePath(repoRoot, file)} contains '{token}'");
                }
            }
        }

        var loadedResolverTypes = new[]
            {
                typeof(IContextualAuthorizationRouter).Assembly,
                typeof(AlphaZero.Modules.Courses.Domain.Aggregates.Courses.Course).Assembly,
                typeof(AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourse.GetCourseQuery).Assembly
            }
            .SelectMany(a => a.GetTypes())
            .Where(t => RemovedResolverTokens.Contains(t.Name, StringComparer.Ordinal))
            .Select(t => t.FullName)
            .ToList();

        violations.Should().BeEmpty("ADR-0022 removes the unused IArnResolver / CourseArnResolver stub.");
        loadedResolverTypes.Should().BeEmpty("ADR-0022 removes the unused IArnResolver / CourseArnResolver stub.");
    }

    private static bool IsBuildArtifact(string filePath) =>
        filePath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
        filePath.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static string FindRepoRoot()
    {
        var current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "AlphaZero.sln")))
                return current;

            current = Directory.GetParent(current)?.FullName;
        }

        throw new InvalidOperationException("Could not locate AlphaZero.sln from test base directory.");
    }
}
