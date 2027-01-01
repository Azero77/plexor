using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Modules.Identity.Domain.Models.Principals;
using AlphaZero.Modules.Identity.Domain.Models.Principals.Policies;
using AlphaZero.Modules.Identity.Domain.Repositories;
using AlphaZero.Modules.Identity.Infrastructure.Models;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using AlphaZero.Shared.Domain;
using AlphaZero.Shared.Infrastructure.Repositores;
using MassTransit.Serialization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.EntityFrameworkCore;
using System.Reflection;

namespace AlphaZero.Modules.Identity.Infrastructure.Repositories;

public class TenantUserPrincipalAssignmentRepository : BaseRepository<AppDbContext, TenantUserPrincipalAssignment>, ITenantUserPrincipalAssignmentRepository
{
    private readonly IPrincipalRepository _principalRepository;
    public TenantUserPrincipalAssignmentRepository(AppDbContext context, IPrincipalRepository principalRepository) : base(context)
    {
        _principalRepository = principalRepository;
    }

    public virtual async Task<TenantUserPrincipalAssignment?> GetActiveAssignment(Guid tenantUserId, string? resourceArn = null, CancellationToken token = default)
    {
        //the resource will be az:{serviceType}:{tenantId}:{resourcePath}
        // we will see if any record in the database matched to check if the requested resourceArn is contained inside the Record
        //lets say there is a course with az:course:TenantA:course/math101
        //and the resource that needs a permission to pass is a video inside it like az:video:TenantA:course/math101/section/SectionA/Item/ItemB/videoA
        //because course/math101 is contained inside the requested arn it will evaluate to true because the video is contained inside the course
        //if multiple assignments to the same user for the requested resource was found, we will get the latest one for it
        if(resourceArn is null)
            return await _context.TenantPrincipalAssignments.FirstOrDefaultAsync(s => s.TenantUserId == tenantUserId, token);

        // Predicate filters on the mapped TenantUserId column — traversing .TenantUser here makes
        // the tenant-query-filtered nav JOIN untranslatable (spec-34 grant-consumer fault).
        var assignmentsForUser = await _context.TenantPrincipalAssignments
            .AsNoTracking()
            .Include(s => s.TenantUser)
            .Where(t => t.TenantUserId == tenantUserId)
            .ToListAsync(token);

        var assignment = SelectActiveAssignment(assignmentsForUser, resourceArn);

        if (assignment is null) return null;
        // we need to load the principal and policy for the assignment because they are not loaded in the query above

        var principal = await _principalRepository.GetById(assignment.PrincipalId, token);
        assignment.AttachPrincipal(principal!);

        return assignment;

    }

    public static TenantUserPrincipalAssignment? SelectActiveAssignment(
        IEnumerable<TenantUserPrincipalAssignment> assignments,
        string resourceArn)
    {
        var targetArn = ResourceArn.Create(resourceArn).Value;
        var path = targetArn.ResourcePath;
        var targetTenantSegment = targetArn.TenantIdString;

        return assignments
            .Where(a =>
                a.Resource.IsRequestedPathContainedInResource(path)
                || IsTenantRootFallbackMatch(a, targetTenantSegment))
            .OrderByDescending(a => a.Resource.Service == "tenant" ? 0 : 1)
            .ThenByDescending(a => a.TimeCreated)
            .FirstOrDefault();
    }

    private static bool IsTenantRootFallbackMatch(TenantUserPrincipalAssignment assignment, string targetTenantSegment)
    {
        if (assignment.TenantId == Guid.Empty)
            return false;

        var tenantIdString = assignment.TenantId.ToString();
        return assignment.Resource.Service == "tenant"
            && string.Equals(assignment.Resource.TenantIdString, tenantIdString, StringComparison.OrdinalIgnoreCase)
            && string.Equals(assignment.Resource.ResourcePath, $"tenants/tenant/{tenantIdString}", StringComparison.OrdinalIgnoreCase)
            && string.Equals(targetTenantSegment, tenantIdString, StringComparison.OrdinalIgnoreCase);
    }

    public virtual async Task<TenantUserPrincipalAssignment?> GetAssignmentAsync(
        Guid tenantUserId,
        string resourceArn,
        Guid principalId,
        CancellationToken token = default)
    {
        var arnResult = ResourceArn.Create(resourceArn);
        if (arnResult.IsError)
            return null;

        var normalizedArn = arnResult.Value.Value;
        var query = _context.TenantPrincipalAssignments.AsQueryable();

        // Allow tenant-scoped idempotency checks during flows without a tenant claim (e.g. exchange-tenant-token)
        // by bypassing the ambient query filter and scoping explicitly to the ARN's tenant segment.
        if (Guid.TryParse(arnResult.Value.TenantIdString, out var arnTenantId) && arnTenantId != Guid.Empty)
        {
            query = query.IgnoreQueryFilters().Where(t => t.TenantId == arnTenantId);
        }

        var candidates = await query
            .Include(s => s.TenantUser)
            .Where(t => t.TenantUserId == tenantUserId && t.PrincipalId == principalId)
            .ToListAsync(token);

        return candidates.FirstOrDefault(a => a.Resource.Value == normalizedArn);
    }

    public async Task<IReadOnlyList<TenantUserPrincipalAssignment>> GetAllAssignmentsEagerAsync(Guid tenantUserId, CancellationToken token = default)
    {
        var assignments = await _context.TenantPrincipalAssignments
            .AsNoTracking()
            .Include(s => s.TenantUser)
            .Where(t => t.TenantUserId == tenantUserId)
            .ToListAsync(token);

        foreach(var assignment in assignments)
        {
            var principal = await _principalRepository.GetById(assignment.PrincipalId, token);
            if (principal != null)
                assignment.AttachPrincipal(principal);
        }

        return assignments;
    }
}
