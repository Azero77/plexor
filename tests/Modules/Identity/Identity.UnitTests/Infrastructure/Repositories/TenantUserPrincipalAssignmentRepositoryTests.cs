using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Modules.Identity.Infrastructure.Repositories;
using AlphaZero.Shared.Infrastructure.Tenats;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;

namespace AlphaZero.Modules.Identity.UnitTests.Infrastructure.Repositories;

public class TenantUserPrincipalAssignmentRepositoryTests : IDisposable
{
    private readonly Guid _tenantId = Guid.NewGuid();
    private readonly AppDbContext _dbContext;
    private readonly PrincipalRepository _principalRepository;
    private readonly TenantUserPrincipalAssignmentRepository _assignmentRepository;

    public TenantUserPrincipalAssignmentRepositoryTests()
    {
        var tenantProvider = Substitute.For<ITenantProvider>();
        tenantProvider.GetTenant().Returns(_tenantId);

        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"identity-repo-{Guid.NewGuid()}")
            .Options;

        _dbContext = new TestIdentityDbContext(options, tenantProvider);
        _principalRepository = new PrincipalRepository(_dbContext);
        _assignmentRepository = new TenantUserPrincipalAssignmentRepository(_dbContext, _principalRepository);
    }

    public void Dispose() => _dbContext.Dispose();

    [Fact]
    public async Task GetAssignmentAsync_Should_MatchExactPrincipal_AndLeaveSiblingAssignmentIntact()
    {
        var user = TenantUser.Create(_tenantId, "sub-1", "Student").Value;
        var p1 = Principal.Create(Guid.NewGuid(), "p1", "hash", "P1", PrincipalType.Role, null, _tenantId).Value;
        var p2 = Principal.Create(Guid.NewGuid(), "p2", "hash", "P2", PrincipalType.Role, null, _tenantId).Value;

        _dbContext.TenantUsers.Add(user);
        _principalRepository.Add(p1);
        _principalRepository.Add(p2);

        var courseArn = $"az:course:{_tenantId}:course/{Guid.NewGuid()}";
        var a1 = TenantUserPrincipalAssignment.Create(_tenantId, user, p1, courseArn, DateTime.UtcNow.AddMinutes(-5)).Value;
        var a2 = TenantUserPrincipalAssignment.Create(_tenantId, user, p2, courseArn, DateTime.UtcNow).Value;
        _assignmentRepository.Add(a1);
        _assignmentRepository.Add(a2);
        await _dbContext.SaveChangesAsync();

        var found = await _assignmentRepository.GetAssignmentAsync(user.Id, courseArn, p1.Id);
        found.Should().NotBeNull();
        found!.Id.Should().Be(a1.Id);

        _assignmentRepository.Remove(found);
        await _dbContext.SaveChangesAsync();

        var remaining = await _dbContext.TenantPrincipalAssignments.ToListAsync();
        remaining.Should().ContainSingle(a => a.Id == a2.Id && a.PrincipalId == p2.Id);
    }

    [Fact]
    public async Task GetActiveAssignment_Should_StillReturnAssignment_WhenPrincipalIsSoftDeleted()
    {
        var user = TenantUser.Create(_tenantId, "sub-2", "Student").Value;
        var retired = Principal.Create(Guid.NewGuid(), "retired", "hash", "Retired", PrincipalType.Role, null, _tenantId, isDeleted: true).Value;
        _dbContext.TenantUsers.Add(user);
        _principalRepository.Add(retired);

        var courseArn = $"az:course:{_tenantId}:course/{Guid.NewGuid()}";
        var assignment = TenantUserPrincipalAssignment.Create(_tenantId, user, retired, courseArn, DateTime.UtcNow).Value;
        _assignmentRepository.Add(assignment);
        await _dbContext.SaveChangesAsync();

        var active = await _assignmentRepository.GetActiveAssignment(user.Id, courseArn);
        active.Should().NotBeNull();
        active!.Principal.Should().NotBeNull();
        active.Principal.IsDeleted.Should().BeTrue();
    }

    private sealed class TestIdentityDbContext(DbContextOptions<AppDbContext> options, ITenantProvider tenantProvider)
        : AppDbContext(options, tenantProvider)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<AlphaZero.Modules.Identity.Infrastructure.Models.ConditionDefinition>()
                .Ignore(c => c.InnerCondition);
            modelBuilder.Entity<ManagedPolicy>().Ignore(m => m.Statements);
        }
    }
}
