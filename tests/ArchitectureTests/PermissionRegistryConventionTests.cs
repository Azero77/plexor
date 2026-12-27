using System.Text.RegularExpressions;
using AlphaZero.Shared.Authorization;
using FluentAssertions;

namespace AlphaZero.ArchitectureTests;

public class PermissionRegistryConventionTests
{
    private static readonly Regex AccessControlCallRegex = new(
        @"\.AccessControl\(\s*""([^""]+)""",
        RegexOptions.Compiled);

    [Fact]
    public void AllEndpointAccessControlActions_MustBeRegisteredInPermissionRegistry()
    {
        var repoRoot = FindRepoRoot();
        var apiDir = Path.Combine(repoRoot, "src", "alphazero-api");

        var missing = new List<string>();
        var discoveredActions = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(apiDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var content = File.ReadAllText(file);
            foreach (Match match in AccessControlCallRegex.Matches(content))
            {
                var action = match.Groups[1].Value;
                discoveredActions.Add(action);

                if (!PermissionRegistry.IsRegistered(action))
                {
                    missing.Add($"{Path.GetRelativePath(repoRoot, file)}: '{action}'");
                }
            }
        }

        discoveredActions.Should().NotBeEmpty("endpoints should declare AccessControl actions");
        missing.Should().BeEmpty("every AccessControl action must be registered in PermissionRegistry with Platform or Tenant scope");
    }

    [Fact]
    public void PermissionRegistry_DefinitionsMustBeUniqueAndTagged()
    {
        PermissionRegistry.All.Should().NotBeEmpty();

        var names = PermissionRegistry.All.Select(p => p.Name).ToList();
        names.Should().OnlyHaveUniqueItems("each permission name must be registered once");

        foreach (var permission in PermissionRegistry.All)
        {
            permission.Name.Should().NotBeNullOrWhiteSpace();
            Enum.IsDefined(permission.Scope).Should().BeTrue($"permission '{permission.Name}' must have a valid PermissionScope");
        }
    }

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
