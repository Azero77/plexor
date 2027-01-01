using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;

public enum ManagedPolicyClassification
{
    TenantAssignable = 0,
    Platform = 1
}

public class ManagedPolicy : Entity, IPolicy
{
    public PolicyType Type => PolicyType.Managed;
    public string Name { get; private set; } = string.Empty;
    public ManagedPolicyClassification Classification { get; private set; } = ManagedPolicyClassification.TenantAssignable;
    public List<ManagedPolicyStatement> Statements { get; private set; } = new List<ManagedPolicyStatement>();

    private ManagedPolicy() { } // EF and JSON

    public ManagedPolicy(
        Guid id,
        string name,
        List<ManagedPolicyStatement> statements,
        ManagedPolicyClassification classification = ManagedPolicyClassification.TenantAssignable) : base(id)
    {
        Name = name;
        Statements = statements;
        Classification = classification;
    }

    public void Update(
        string name,
        List<ManagedPolicyStatement> statements,
        ManagedPolicyClassification? classification = null)
    {
        Name = name;
        Statements = statements;
        if (classification.HasValue)
            Classification = classification.Value;
    }

    public ErrorOr<IReadOnlyCollection<PolicyStatement>> GetPolicyStatements(string? scope, Guid tenantId)
    {
        if (scope is null)
            return Error.Validation("Identity.Policy.Validation", "Scope is required.");

        var patternResult = ResourcePattern.Create(scope);
        if (patternResult.IsError)
            return patternResult.Errors;

        var result = new List<PolicyStatement>();

        foreach (var item in Statements)
        {
            ErrorOr<PolicyStatement> policyStatement = PolicyStatement.Create(
                item.Sid,
                item.Actions,
                item.Effect,
                new List<ResourcePattern> { patternResult.Value },
                item.Condition);
            if (policyStatement.IsError)
                return policyStatement.Errors;
            result.Add(policyStatement.Value);
        }

        return result;
    }
}
