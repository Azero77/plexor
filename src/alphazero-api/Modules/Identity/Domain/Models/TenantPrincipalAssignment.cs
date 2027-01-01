using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Identity.Domain.Models;

public class TenantUserPrincipalAssignment : AggregateRoot, IDomainTenantOwned
{
    private TenantUserPrincipalAssignment(Guid id, Guid tenantId, TenantUser tenantUser, Principal principal, ResourceArn arn, DateTime createdAt, DateTimeOffset? expiresAt = null)
        : base(id)
    {
        TenantId = tenantId;
        TenantUser = tenantUser;
        TenantUserId = tenantUser.Id;
        Principal = principal;
        PrincipalId = principal.Id;
        Resource = arn;
        TimeCreated = createdAt;
        ExpiresAt = expiresAt;
    }
    private TenantUserPrincipalAssignment() // ef core
    {
    }
    //for example, a student in a course can have a principal assignment with the scope of that course, and another assignment with the scope of another course, both with the same role principal but different scopes, this allows for more flexible and fine-grained access control.
    //imaging having a student role principal for each course, it would be a mess, instead we have one student role principal and assign it to the tenant user with different scopes for each course.
    //and the principal here should be global and tenant agnostic with TenantId = null and ResourceId = null, and the scope of the assignment will determine the effective scope of the principal for that tenant user.

    public Guid TenantId { get; private set; }

    /// <summary>
    /// Mapped FK column ("TenantUserId"). Filtering assignments must use THIS column, never the
    /// <see cref="TenantUser"/> navigation: the tenant query filter (TenantOwnedEntityConfiguration)
    /// applies to both sides of the navigation JOIN, and EF Core cannot translate that join inside
    /// a FirstOrDefault predicate ("could not be translated") — which faulted the
    /// EnrollmentCreatedIntegrationEventConsumer grant path. Same class of defect as the unmapped
    /// Principal navigation (query by PrincipalId column).
    /// </summary>
    public Guid TenantUserId { get; private set; }
    public TenantUser TenantUser { get; private set; } = null!;
    public Principal Principal { get; private set; } = null!;
    public Guid PrincipalId { get; private set; }
    public ResourceArn Resource { get; private set; } = null!;
    public DateTime TimeCreated { get; private set; }
    public DateTimeOffset? ExpiresAt { get; private set; }
    public IReadOnlyCollection<IPolicy> Policies => Principal.Policies;

    /// <summary>
    /// For persistence and cache rehydration only.
    /// </summary>
    public static TenantUserPrincipalAssignment Hydrate(Guid id, Guid tenantId, TenantUser tenantUser, Principal principal, ResourceArn resource, DateTime timeCreated, DateTimeOffset? expiresAt = null)
        => new(id, tenantId, tenantUser, principal, resource, timeCreated, expiresAt);

    public static ErrorOr<TenantUserPrincipalAssignment> Create(Guid tenantId, TenantUser tenantUser, Principal principal, string resourceArn, DateTime createdAt, DateTimeOffset? expiresAt = null)
    {
        if (principal.PrincipalScope is not null)
        {
            return Error.Validation("Assignment.Principal", "Principal used for assignment must not have a pre-defined scope (PrincipalScope must be null).");
        }

        ErrorOr<ResourceArn> resource = ResourceArn.Create(resourceArn);
        if (resource.IsError)
        {
            return resource.Errors;
        }
        return new TenantUserPrincipalAssignment(Guid.NewGuid(), tenantId, tenantUser, principal, resource.Value, createdAt, expiresAt);
    }

    public ErrorOr<Success> AttachPrincipal(Principal principal)
    { 
        if (principal.PrincipalScope is not null)
        {
            return Error.Validation("Assignment.Principal", "Principal used for assignment must not have a pre-defined scope (PrincipalScope must be null).");
        }
        Principal = principal;
        PrincipalId = principal.Id;
        return Result.Success;
     }
}
