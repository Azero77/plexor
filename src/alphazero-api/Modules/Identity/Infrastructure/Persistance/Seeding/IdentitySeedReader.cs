using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Infrastructure.Auth;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Shared.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AlphaZero.Modules.Identity.Infrastructure.Persistance.Seeding;

public static class IdentitySeedReader
{
    public static (List<Principal> principals, List<ManagedPolicy> managedPolicies) GetData()
    {
        var domainAssembly = typeof(Principal).Assembly;
        var assemblyPath = Path.GetDirectoryName(domainAssembly.Location) ?? "";
        
        var managedPoliciesPath = Path.Combine(assemblyPath, "SeedData", "ManagedPolicies.json");
        var principalTemplatesPath = Path.Combine(assemblyPath, "SeedData", "PrincipalTemplates.json");

        if (!File.Exists(managedPoliciesPath))
        {
            var current = Directory.GetCurrentDirectory();
            var basePath = current;
            while (!string.IsNullOrEmpty(current))
            {
                if (File.Exists(Path.Combine(current, "AlphaZero.sln")))
                {
                    basePath = current;
                    break;
                }
                current = Directory.GetParent(current)?.FullName;
            }
            managedPoliciesPath = Path.Combine(basePath, "src", "alphazero-api", "Modules", "Identity", "Domain", "SeedData", "ManagedPolicies.json");
            principalTemplatesPath = Path.Combine(basePath, "src", "alphazero-api", "Modules", "Identity", "Domain", "SeedData", "PrincipalTemplates.json");
        }

        var managedPoliciesJson = File.ReadAllText(managedPoliciesPath);
        var managedPolicyJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        };
        var managedPolicies = JsonSerializer.Deserialize<List<ManagedPolicy>>(managedPoliciesJson, managedPolicyJsonOptions) ?? new();

        var principalTemplateJson = File.ReadAllText(principalTemplatesPath);
        JsonNode? princpalTemplatesNode = JsonNode.Parse(principalTemplateJson);
        if (princpalTemplatesNode is null) throw new InvalidDataException("Could not parse Identity seed data.");

        var principals = new List<Principal>();

        foreach (var p in princpalTemplatesNode.AsArray())
        {
            var id = Guid.Parse(p!["Id"]!.GetValue<string>());
            var name = p["Name"]?.GetValue<string>() ?? "";
            var type = Enum.Parse<PrincipalType>(p["PrincipalType"]?.GetValue<string>() ?? "User", true);
            
            string passwordHash = "system-role";
            string? scope = null;

            if (type == PrincipalType.User)
            {
                // Basic SHA256 hash for "admin"
                using var sha256 = System.Security.Cryptography.SHA256.Create();
                var bytes = sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes("admin"));
                passwordHash = Convert.ToBase64String(bytes);
                scope = ResourcePattern.All.Value; // Not managed
            }

            // Seeding global principals for now with global tenant (Guid.Empty)
            var principalResult = Principal.Create(id, name.ToLowerInvariant(), passwordHash, name, type, scope, Guid.Empty);
            
            if (principalResult.IsError) continue;

            var principal = principalResult.Value;
            
            var policyNames = p["ManagedPolicies"]!.AsArray().Select(node => node!.GetValue<string>()).ToList();
            var matchedPolicies = managedPolicies.Where(mp => policyNames.Contains(mp.Name)).ToList();

            foreach (var policy in matchedPolicies)
            {
                principal.AddPolicy(policy);
            }
            
            principals.Add(principal);
        }

        return (principals, managedPolicies);
    }

    public static async Task SeedAsync(AppDbContext context, bool includeDevUsers = false)
    {
        var (principals, managedPolicies) = GetData();

        if (!includeDevUsers)
        {
            var devOnlyPolicyIds = principals
                .Where(p => p.PrincipalType == PrincipalType.User)
                .SelectMany(p => p.Policies.OfType<ManagedPolicy>())
                .Select(mp => mp.Id)
                .ToHashSet();

            principals = principals
                .Where(p => p.PrincipalType != PrincipalType.User)
                .ToList();

            var nonDevReferencedPolicyIds = principals
                .SelectMany(p => p.Policies.OfType<ManagedPolicy>())
                .Select(mp => mp.Id)
                .ToHashSet();

            devOnlyPolicyIds.ExceptWith(nonDevReferencedPolicyIds);

            managedPolicies = managedPolicies
                .Where(mp => !devOnlyPolicyIds.Contains(mp.Id))
                .ToList();
        }

        // Seed or upsert Managed Policies
        foreach (var policy in managedPolicies)
        {
            var existingPolicy = await context.ManagedPolicies.FirstOrDefaultAsync(mp => mp.Id == policy.Id);
            if (existingPolicy == null)
            {
                context.ManagedPolicies.Add(policy);
            }
            else if (existingPolicy.Name != policy.Name ||
                     existingPolicy.Classification != policy.Classification ||
                     !StatementsEqual(existingPolicy.Statements, policy.Statements))
            {
                existingPolicy.Update(policy.Name, policy.Statements.ToList(), policy.Classification);
            }
        }
        await context.SaveChangesAsync();

        // Load all tracked managed policies from database to prevent duplicate tracking issues
        var dbManagedPolicies = await context.ManagedPolicies.ToListAsync();

        // Seed or synchronize Principals
        foreach (var principal in principals)
        {
            var desiredPolicies = dbManagedPolicies
                .Where(mp => principal.Policies.OfType<ManagedPolicy>().Any(pmp => pmp.Id == mp.Id))
                .ToList();

            var existingPrincipal = await context.Principals
                .Include(p => p.ManagedPolicies)
                .FirstOrDefaultAsync(p => p.Id == principal.Id);

            if (existingPrincipal == null)
            {
                var principalData = new PrincipalDataModel
                {
                    Id = principal.Id,
                    Username = principal.Username,
                    PasswordHash = principal.PasswordHash,
                    Name = principal.Name,
                    PrincipalType = principal.PrincipalType,
                    PrincipalScopePattern = principal.PrincipalScope?.Value,
                    TenantId = principal.TenantId,
                    InlinePolicies = principal.Policies.OfType<InlinePolicy>().ToList(),
                    ManagedPolicies = desiredPolicies
                };

                context.Principals.Add(principalData);
            }
            else
            {
                // Update existing principal in case seed data changed (e.g. password hash)
                existingPrincipal.Username = principal.Username;
                existingPrincipal.PasswordHash = principal.PasswordHash;
                existingPrincipal.Name = principal.Name;
                existingPrincipal.PrincipalType = principal.PrincipalType;
                existingPrincipal.PrincipalScopePattern = principal.PrincipalScope?.Value;
                existingPrincipal.TenantId = principal.TenantId;

                var existingPolicyIds = existingPrincipal.ManagedPolicies.Select(mp => mp.Id).ToHashSet();
                var desiredPolicyIds = desiredPolicies.Select(mp => mp.Id).ToHashSet();

                if (!existingPolicyIds.SetEquals(desiredPolicyIds))
                {
                    existingPrincipal.ManagedPolicies.Clear();
                    foreach (var mp in desiredPolicies)
                    {
                        existingPrincipal.ManagedPolicies.Add(mp);
                    }
                }
            }
        }
        await context.SaveChangesAsync();
    }

    private static bool StatementsEqual(
        IReadOnlyCollection<ManagedPolicyStatement> left,
        IReadOnlyCollection<ManagedPolicyStatement> right)
    {
        if (left.Count != right.Count)
            return false;

        var remaining = right.ToList();
        foreach (var statement in left)
        {
            var matchIndex = remaining.FindIndex(candidate => StatementEqual(statement, candidate));
            if (matchIndex < 0)
                return false;

            remaining.RemoveAt(matchIndex);
        }

        return true;
    }

    private static bool StatementEqual(ManagedPolicyStatement left, ManagedPolicyStatement right) =>
        string.Equals(left.Sid, right.Sid, StringComparison.Ordinal) &&
        left.Effect == right.Effect &&
        ActionsEqual(left.Actions, right.Actions) &&
        ConditionEqual(left.Condition, right.Condition);

    private static bool ActionsEqual(IReadOnlyCollection<string> left, IReadOnlyCollection<string> right)
    {
        if (left.Count != right.Count)
            return false;

        var leftSorted = left.OrderBy(static a => a, StringComparer.Ordinal);
        var rightSorted = right.OrderBy(static a => a, StringComparer.Ordinal);
        return leftSorted.SequenceEqual(rightSorted, StringComparer.Ordinal);
    }

    private static bool ConditionEqual(IConditionNode? left, IConditionNode? right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left is null || right is null || left.GetType() != right.GetType())
            return false;

        return (left, right) switch
        {
            (ConditionNode l, ConditionNode r) =>
                string.Equals(l.Property, r.Property, StringComparison.Ordinal) &&
                l.Operator == r.Operator &&
                JsonElement.DeepEquals(l.Value, r.Value),
            (ConditionReferenceNode l, ConditionReferenceNode r) =>
                string.Equals(l.ReferenceName, r.ReferenceName, StringComparison.Ordinal),
            (NotNode l, NotNode r) =>
                ConditionEqual(l.Condition, r.Condition),
            (AndNode l, AndNode r) =>
                ConditionListEqual(l.Conditions, r.Conditions),
            (OrNode l, OrNode r) =>
                ConditionListEqual(l.Conditions, r.Conditions),
            _ => false
        };
    }

    private static bool ConditionListEqual(
        IReadOnlyCollection<IConditionNode> left,
        IReadOnlyCollection<IConditionNode> right)
    {
        if (left.Count != right.Count)
            return false;

        var remaining = right.ToList();
        foreach (var node in left)
        {
            var matchIndex = remaining.FindIndex(candidate => ConditionEqual(node, candidate));
            if (matchIndex < 0)
                return false;

            remaining.RemoveAt(matchIndex);
        }

        return true;
    }
}
