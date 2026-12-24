using AlphaZero.Modules.Tenants.Domain;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Xunit;

namespace AlphaZero.Modules.Tenants.UnitTests.Domain;

public class TenantAggregateTests
{
    [Fact]
    public void Create_WithoutBranding_ShouldDefaultToPrecisionBlueAndEmitDomainEvent()
    {
        // Act
        var tenant = Tenant.Create("Alpha Academy", "alpha");

        // Assert
        tenant.Name.Should().Be("Alpha Academy");
        tenant.Subdomain.Should().Be("alpha");
        tenant.Status.Should().Be(TenantStatus.Active);
        tenant.Branding.Should().NotBeNull();
        tenant.Branding.PrimaryColor.Should().Be("#2563eb");

        var domainEvents = tenant.PopDomainEvents().ToList();
        domainEvents.Should().ContainSingle(e => e is TenantCreatedDomainEvent);
        var createdEvent = (TenantCreatedDomainEvent)domainEvents.First();
        createdEvent.TenantId.Should().Be(tenant.Id);
        createdEvent.Name.Should().Be("Alpha Academy");
        createdEvent.Subdomain.Should().Be("alpha");
    }

    [Fact]
    public void Create_WithCustomBranding_ShouldStoreBranding()
    {
        // Arrange
        var branding = TenantBranding.Create("#1E3A8A", "#F59E0B", "https://example.com/logo.svg").Value;

        // Act
        var tenant = Tenant.Create("Harvard Prep", "harvard", branding);

        // Assert
        tenant.Branding.PrimaryColor.Should().Be("#1E3A8A");
        tenant.Branding.SecondaryColor.Should().Be("#F59E0B");
        tenant.Branding.LogoUrl.Should().Be("https://example.com/logo.svg");
    }

    [Fact]
    public void UpdateBranding_ShouldUpdateValueAndEmitTenantBrandingUpdatedDomainEvent()
    {
        // Arrange
        var tenant = Tenant.Create("MIT Online", "mit");
        tenant.PopDomainEvents(); // Clear creation event

        var newBranding = TenantBranding.Create("#059669", "#F97316").Value;

        // Act
        var result = tenant.UpdateBranding(newBranding);

        // Assert
        result.IsError.Should().BeFalse();
        tenant.Branding.PrimaryColor.Should().Be("#059669");
        tenant.Branding.SecondaryColor.Should().Be("#F97316");

        var domainEvents = tenant.PopDomainEvents().ToList();
        domainEvents.Should().ContainSingle(e => e is TenantBrandingUpdatedDomainEvent);
        var brandingEvent = (TenantBrandingUpdatedDomainEvent)domainEvents.First();
        brandingEvent.TenantId.Should().Be(tenant.Id);
        brandingEvent.Subdomain.Should().Be("mit");
        brandingEvent.Branding.PrimaryColor.Should().Be("#059669");
    }

    [Fact]
    public void Create_ShouldImplementSoftDeletableAndStartNotDeleted()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");

        tenant.Should().BeAssignableTo<ISoftDeletable>();
        tenant.IsDeleted.Should().BeFalse();
        tenant.OnDeleted.Should().BeNull();
    }

    [Fact]
    public void Suspend_FromActive_ShouldTransitionToSuspendedAndEmitEvent()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        tenant.PopDomainEvents();

        var result = tenant.Suspend();

        result.IsError.Should().BeFalse();
        tenant.Status.Should().Be(TenantStatus.Suspended);
        var events = tenant.PopDomainEvents().ToList();
        events.Should().ContainSingle(e => e is TenantSuspendedDomainEvent);
        var suspended = (TenantSuspendedDomainEvent)events.Single();
        suspended.TenantId.Should().Be(tenant.Id);
        suspended.Subdomain.Should().Be("alpha");
    }

    [Fact]
    public void Suspend_WhenAlreadySuspended_ShouldReturnConflict()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        tenant.Suspend();

        var result = tenant.Suspend();

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.AlreadySuspended");
    }

    [Fact]
    public void Activate_FromSuspended_ShouldTransitionToActiveAndEmitEvent()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        tenant.Suspend();
        tenant.PopDomainEvents();

        var result = tenant.Activate();

        result.IsError.Should().BeFalse();
        tenant.Status.Should().Be(TenantStatus.Active);
        var events = tenant.PopDomainEvents().ToList();
        events.Should().ContainSingle(e => e is TenantActivatedDomainEvent);
        var activated = (TenantActivatedDomainEvent)events.Single();
        activated.TenantId.Should().Be(tenant.Id);
        activated.Subdomain.Should().Be("alpha");
    }

    [Fact]
    public void Activate_WhenAlreadyActive_ShouldReturnConflict()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");

        var result = tenant.Activate();

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.AlreadyActive");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Deactivate_FromActiveOrSuspended_ShouldTransitionToDeactivatedAndEmitEvent(bool suspendFirst)
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        if (suspendFirst)
        {
            tenant.Suspend();
        }
        tenant.PopDomainEvents();

        var result = tenant.Deactivate();

        result.IsError.Should().BeFalse();
        tenant.Status.Should().Be(TenantStatus.Deactivated);
        var events = tenant.PopDomainEvents().ToList();
        events.Should().ContainSingle(e => e is TenantDeactivatedDomainEvent);
        var deactivated = (TenantDeactivatedDomainEvent)events.Single();
        deactivated.TenantId.Should().Be(tenant.Id);
        deactivated.Subdomain.Should().Be("alpha");
    }

    [Fact]
    public void Deactivate_WhenAlreadyDeactivated_ShouldReturnConflict()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        tenant.Deactivate();

        var result = tenant.Deactivate();

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.AlreadyDeactivated");
    }

    [Fact]
    public void Activate_WhenDeactivated_ShouldReturnConflict()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        tenant.Deactivate();

        var result = tenant.Activate();

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.Deactivated");
        tenant.Status.Should().Be(TenantStatus.Deactivated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdateDetails_WhenActiveOrSuspended_ShouldSucceed(bool suspendFirst)
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        if (suspendFirst)
        {
            tenant.Suspend();
        }

        var result = tenant.UpdateDetails("Updated Academy");

        result.IsError.Should().BeFalse();
        tenant.Name.Should().Be("Updated Academy");
    }

    [Fact]
    public void UpdateDetails_WhenDeactivated_ShouldReturnConflict()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        tenant.Deactivate();

        var result = tenant.UpdateDetails("Updated Academy");

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.Deactivated");
        tenant.Name.Should().Be("Alpha Academy");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdateBranding_WhenActiveOrSuspended_ShouldSucceedAndEmitEvent(bool suspendFirst)
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        if (suspendFirst)
        {
            tenant.Suspend();
        }
        tenant.PopDomainEvents();
        var branding = TenantBranding.Create("#059669", "#F97316").Value;

        var result = tenant.UpdateBranding(branding);

        result.IsError.Should().BeFalse();
        tenant.Branding.PrimaryColor.Should().Be("#059669");
        tenant.PopDomainEvents().Should().ContainSingle(e => e is TenantBrandingUpdatedDomainEvent);
    }

    [Fact]
    public void UpdateBranding_WhenDeactivated_ShouldReturnConflict()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        tenant.Deactivate();
        tenant.PopDomainEvents();
        var branding = TenantBranding.Create("#059669", "#F97316").Value;

        var result = tenant.UpdateBranding(branding);

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.Deactivated");
        tenant.Branding.PrimaryColor.Should().Be(TenantBranding.Default.PrimaryColor);
        tenant.PopDomainEvents().Should().BeEmpty();
    }

    [Fact]
    public void Suspend_WhenDeactivated_ShouldReturnConflict()
    {
        var tenant = Tenant.Create("Alpha Academy", "alpha");
        tenant.Deactivate();

        var result = tenant.Suspend();

        result.IsError.Should().BeTrue();
        result.FirstError.Type.Should().Be(ErrorType.Conflict);
        result.FirstError.Code.Should().Be("Tenant.Deactivated");
        tenant.Status.Should().Be(TenantStatus.Deactivated);
    }

    [Theory]
    [InlineData("  ALPHA  ", "alpha")]
    [InlineData("\tAlpha-Academy-1\r\n", "alpha-academy-1")]
    public void NormalizeSubdomain_ShouldTrimAndLowercase(string raw, string expected)
    {
        Tenant.NormalizeSubdomain(raw).Should().Be(expected);
    }

    [Fact]
    public void Create_ShouldTrimAndLowercaseSubdomain()
    {
        var tenant = Tenant.Create("Alpha Academy", "  ALPHA-1  ");

        tenant.Subdomain.Should().Be("alpha-1");
        var createdEvent = (TenantCreatedDomainEvent)tenant.PopDomainEvents().Single();
        createdEvent.Subdomain.Should().Be("alpha-1");
    }

    [Fact]
    public void CreateWithId_ShouldTrimAndLowercaseSubdomain()
    {
        var id = Guid.NewGuid();
        var tenant = Tenant.CreateWithId(id, "Alpha Academy", "  ALPHA-2  ");

        tenant.Id.Should().Be(id);
        tenant.Subdomain.Should().Be("alpha-2");
    }
}
