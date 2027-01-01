using System.Reflection;
using AlphaZero.API.Shared;
using AlphaZero.Modules.Notifications;
using FastEndpoints;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace AlphaZero.ArchitectureTests;

public class NotificationsArchitectureTests
{
    private static readonly Assembly NotificationsAssembly = typeof(NotificationsModule).Assembly;

    [Fact]
    public void Notifications_ShouldHaveNoCleanArchitectureLayerNamespaces()
    {
        var forbiddenSegments = new[] { ".Domain", ".Application", ".Infrastructure", ".Presentation" };

        var violations = NotificationsAssembly.GetTypes()
            .Where(t => !string.IsNullOrEmpty(t.Namespace))
            .Where(t => forbiddenSegments.Any(seg =>
                t.Namespace!.Contains(seg, StringComparison.Ordinal)))
            .Select(t => t.FullName)
            .ToList();

        violations.Should().BeEmpty(
            "Notifications is a thin module (ADR-0016 P4 / ADR-0019 D4.1) and must not have Domain, Application, Infrastructure, or Presentation layers.");
    }

    [Fact]
    public void Notifications_ShouldHaveNoCleanArchitectureProjectsOnDisk()
    {
        var moduleDir = FindNotificationsModuleDirectory();
        var forbiddenFolders = new[] { "Domain", "Application", "Infrastructure", "Presentation" };

        var existingForbidden = forbiddenFolders
            .Where(folder => Directory.Exists(Path.Combine(moduleDir, folder)))
            .ToList();

        existingForbidden.Should().BeEmpty(
            "Notifications must remain a single-project thin module with no Clean Architecture folders.");
    }

    [Fact]
    public void Notifications_ShouldHaveNoDbContextOrRepositories()
    {
        var dbContexts = NotificationsAssembly.GetTypes()
            .Where(t => typeof(DbContext).IsAssignableFrom(t))
            .Select(t => t.FullName)
            .ToList();

        var repositories = NotificationsAssembly.GetTypes()
            .Where(t => t.Name.EndsWith("Repository", StringComparison.Ordinal))
            .Select(t => t.FullName)
            .ToList();

        dbContexts.Should().BeEmpty("Notifications must not own a DbContext (ADR-0016 P4).");
        repositories.Should().BeEmpty("Notifications must not own repositories (ADR-0016 P4).");
    }

    [Fact]
    public void Notifications_ShouldHaveNoHttpEndpoints()
    {
        var endpointTypes = NotificationsAssembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsClass)
            .Where(t => typeof(AlphaZero.API.Shared.IEndpoint).IsAssignableFrom(t) ||
                        typeof(FastEndpoints.IEndpoint).IsAssignableFrom(t) ||
                        typeof(BaseEndpoint).IsAssignableFrom(t))
            .Select(t => t.FullName)
            .ToList();

        endpointTypes.Should().BeEmpty("Notifications exposes zero HTTP endpoints in MVP (ADR-0016 P4).");
    }

    private static string FindNotificationsModuleDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "alphazero-api", "Modules", "Notifications");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src/alphazero-api/Modules/Notifications.");
    }
}
