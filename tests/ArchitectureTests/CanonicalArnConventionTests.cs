using FluentAssertions;

namespace AlphaZero.ArchitectureTests;

public class CanonicalArnConventionTests
{
    private static readonly string[] ForbiddenTokens =
    [
        "GlobalTenantGuid",
        "az:app:global:app"
    ];

    [Fact]
    public void SourceFiles_MustNotContainLegacyGlobalTenantGuidOrAppArn()
    {
        var repoRoot = FindRepoRoot();
        var srcDir = Path.Combine(repoRoot, "src");

        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            if (!ext.Equals(".cs", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var content = File.ReadAllText(file);
            foreach (var token in ForbiddenTokens)
            {
                if (content.Contains(token, StringComparison.Ordinal))
                {
                    violations.Add($"{Path.GetRelativePath(repoRoot, file)} contains '{token}'");
                }
            }
        }

        violations.Should().BeEmpty("ADR-0017 D2.1 retires GlobalTenantGuid and az:app:global:app");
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
