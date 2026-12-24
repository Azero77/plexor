using System.Reflection;
using AlphaZero.Shared.Application;
using FluentAssertions;
using NetArchTest.Rules;
using Xunit;

namespace AlphaZero.ArchitectureTests;

public class CommandConventionTests
{
    private static readonly Assembly[] Assemblies =
    [
        typeof(AlphaZero.Modules.VideoUploading.Application.IVideoUploadingApplicationMarker).Assembly,
        typeof(AlphaZero.Modules.Courses.Application.Courses.Queries.GetCourse.GetCourseQuery).Assembly,
        typeof(AlphaZero.Modules.Assessments.Application.IAssessmentsApplicationMarker).Assembly,
        typeof(AlphaZero.Modules.Library.Application.Libraries.Queries.ListLibraries.ListLibrariesQuery).Assembly,
        typeof(AlphaZero.Modules.Tenants.Application.Tenants.Queries.ListTenants.ListTenantsQuery).Assembly,
        typeof(AlphaZero.Modules.Identity.Application.IIdentityModule).Assembly,
        typeof(AlphaZero.Modules.Documents.Application.IDocumentsApplicationMarker).Assembly,
        // Payments.Application intentionally uses verb-named ICommand<> records without a 'Command' suffix (56 types);
        // tracked as follow-up drift outside Tenants (#91).
    ];

    // Pre-existing non-Tenants saga message types ending in 'Command' that do not implement ICommand<> (#91).
    private static readonly HashSet<string> PreExistingCommandSuffixDrift = new(StringComparer.Ordinal)
    {
        "AlphaZero.Modules.Documents.Application.Sagas.VerifyDocumentDeduplicationCommand",
        "AlphaZero.Modules.Documents.Application.Sagas.CompleteAlreadyFoundBeforeDocumentProcessingCommand",
        "AlphaZero.Modules.Documents.Application.Sagas.MarkDocumentFaultedCommand",
        "AlphaZero.Modules.Documents.Application.Sagas.DeleteFaultedDocumentCommand",
    };

    [Fact]
    public void Commands_Should_EndWithCommandKeyword()
    {
        var violations = new List<string>();

        foreach (var assembly in Assemblies)
        {
            var result = Types.InAssembly(assembly)
                .That()
                .ImplementInterface(typeof(ICommand<>))
                .Should()
                .HaveNameEndingWith("Command")
                .GetResult();

            if (!result.IsSuccessful)
            {
                violations.Add($"{assembly.GetName().Name}: {string.Join(", ", result.FailingTypeNames ?? [])}");
            }
        }

        violations.Should().BeEmpty("All types implementing ICommand<> must end with 'Command'.");
    }

    [Fact]
    public void TypesEndingWithCommand_Should_ImplementICommand()
    {
        var violations = new List<string>();

        foreach (var assembly in Assemblies)
        {
            var result = Types.InAssembly(assembly)
                .That()
                .HaveNameEndingWith("Command")
                .And()
                .AreNotInterfaces()
                .Should()
                .ImplementInterface(typeof(ICommand<>))
                .GetResult();

            var unexpected = (result.FailingTypeNames ?? [])
                .Where(name => !PreExistingCommandSuffixDrift.Contains(name))
                .ToList();

            if (unexpected.Count > 0)
            {
                violations.Add($"{assembly.GetName().Name}: {string.Join(", ", unexpected)}");
            }
        }

        violations.Should().BeEmpty("All types ending with 'Command' must implement ICommand<>.");
    }
}
