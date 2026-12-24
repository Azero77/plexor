using System.Text.RegularExpressions;
using AlphaZero.Shared.Domain;
using ErrorOr;

namespace AlphaZero.Modules.Tenants.Domain;

public class Tenant : AggregateRoot, ISoftDeletable
{
    public const int MaxSubdomainLength = 64;
    public const string SubdomainPattern = @"^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$";
    public const string SubdomainErrorMessage = "Subdomain must contain only lowercase letters, numbers, and interior hyphens (cannot start or end with a hyphen).";
    private static readonly Regex SubdomainRegex = new(SubdomainPattern, RegexOptions.Compiled);

    public static string NormalizeSubdomain(string subdomain) =>
        subdomain.Trim().ToLowerInvariant();

    public static bool IsValidSubdomainFormat(string subdomain) =>
        SubdomainRegex.IsMatch(NormalizeSubdomain(subdomain));

    public string Name { get; private set; } = default!;
    public string Subdomain { get; private set; } = default!;
    public TenantBranding Branding { get; private set; } = default!;
    public TenantStatus Status { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public bool IsDeleted { get; private set; }
    public DateTime? OnDeleted { get; private set; }

    private Tenant() { }

    private Tenant(
        Guid id,
        string name,
        string subdomain,
        TenantBranding branding,
        TenantStatus status,
        DateTime createdAt) : base(id)
    {
        Name = name;
        Subdomain = subdomain;
        Branding = branding;
        Status = status;
        CreatedAt = createdAt;
    }

    public static Tenant Create(
        string name,
        string subdomain,
        TenantBranding? branding = null)
    {
        var tenant = new Tenant(
            Guid.NewGuid(),
            name,
            NormalizeSubdomain(subdomain),
            branding ?? TenantBranding.Default,
            TenantStatus.Active,
            DateTime.UtcNow);

        tenant.AddDomainEvent(new TenantCreatedDomainEvent(tenant.Id, tenant.Name, tenant.Subdomain));

        return tenant;
    }

    public static Tenant CreateWithId(
        Guid id,
        string name,
        string subdomain,
        TenantBranding? branding = null)
    {
        var tenant = new Tenant(
            id,
            name,
            NormalizeSubdomain(subdomain),
            branding ?? TenantBranding.Default,
            TenantStatus.Active,
            DateTime.UtcNow);

        return tenant;
    }

    private Error? EnsureNotDeactivated(string message) =>
        Status == TenantStatus.Deactivated
            ? Error.Conflict("Tenant.Deactivated", message)
            : null;

    public ErrorOr<Success> UpdateDetails(string name)
    {
        if (EnsureNotDeactivated("Cannot update a deactivated tenant.") is { } error)
            return error;

        Name = name;
        return Result.Success;
    }

    public ErrorOr<Success> UpdateBranding(TenantBranding branding)
    {
        if (EnsureNotDeactivated("Cannot update branding of a deactivated tenant.") is { } error)
            return error;

        Branding = branding;
        AddDomainEvent(new TenantBrandingUpdatedDomainEvent(Id, Subdomain, Branding));
        return Result.Success;
    }

    public ErrorOr<Success> Suspend()
    {
        if (EnsureNotDeactivated("Cannot suspend a deactivated tenant.") is { } error)
            return error;

        if (Status == TenantStatus.Suspended)
            return Error.Conflict("Tenant.AlreadySuspended", "Tenant is already suspended.");

        Status = TenantStatus.Suspended;
        AddDomainEvent(new TenantSuspendedDomainEvent(Id, Subdomain));
        return Result.Success;
    }

    public ErrorOr<Success> Activate()
    {
        if (EnsureNotDeactivated("Cannot activate a deactivated tenant.") is { } error)
            return error;

        if (Status == TenantStatus.Active)
            return Error.Conflict("Tenant.AlreadyActive", "Tenant is already active.");

        Status = TenantStatus.Active;
        AddDomainEvent(new TenantActivatedDomainEvent(Id, Subdomain));
        return Result.Success;
    }

    public ErrorOr<Success> Deactivate()
    {
        if (Status == TenantStatus.Deactivated)
            return Error.Conflict("Tenant.AlreadyDeactivated", "Tenant is already deactivated.");

        Status = TenantStatus.Deactivated;
        AddDomainEvent(new TenantDeactivatedDomainEvent(Id, Subdomain));
        return Result.Success;
    }
}

public class TenantCreatedDomainEvent : DomainEvent
{
    public Guid TenantId { get; }
    public string Name { get; }
    public string Subdomain { get; }

    public TenantCreatedDomainEvent(Guid tenantId, string name, string subdomain)
    {
        TenantId = tenantId;
        Name = name;
        Subdomain = subdomain;
    }
}

public class TenantBrandingUpdatedDomainEvent : DomainEvent
{
    public Guid TenantId { get; }
    public string Subdomain { get; }
    public TenantBranding Branding { get; }

    public TenantBrandingUpdatedDomainEvent(Guid tenantId, string subdomain, TenantBranding branding)
    {
        TenantId = tenantId;
        Subdomain = subdomain;
        Branding = branding;
    }
}

public class TenantSuspendedDomainEvent : DomainEvent
{
    public Guid TenantId { get; }
    public string Subdomain { get; }

    public TenantSuspendedDomainEvent(Guid tenantId, string subdomain)
    {
        TenantId = tenantId;
        Subdomain = subdomain;
    }
}

public class TenantActivatedDomainEvent : DomainEvent
{
    public Guid TenantId { get; }
    public string Subdomain { get; }

    public TenantActivatedDomainEvent(Guid tenantId, string subdomain)
    {
        TenantId = tenantId;
        Subdomain = subdomain;
    }
}

public class TenantDeactivatedDomainEvent : DomainEvent
{
    public Guid TenantId { get; }
    public string Subdomain { get; }

    public TenantDeactivatedDomainEvent(Guid tenantId, string subdomain)
    {
        TenantId = tenantId;
        Subdomain = subdomain;
    }
}