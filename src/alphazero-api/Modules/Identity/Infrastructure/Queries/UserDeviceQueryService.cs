using AlphaZero.Modules.Identity.Application.Users.Queries.GetUserDevices;
using AlphaZero.Modules.Identity.Infrastructure.Persistance;
using ErrorOr;
using Microsoft.EntityFrameworkCore;

namespace AlphaZero.Modules.Identity.Infrastructure.Queries;

public sealed class UserDeviceQueryService(AppDbContext dbContext) : IUserDeviceQueryService
{
    public async Task<ErrorOr<IReadOnlyList<UserDeviceDto>>> GetByTenantUserIdAsync(
        Guid tenantUserId,
        CancellationToken cancellationToken = default)
    {
        var user = await dbContext.TenantUsers
            .AsNoTracking()
            .Include(u => u.Devices)
            .FirstOrDefaultAsync(u => u.Id == tenantUserId, cancellationToken);

        if (user is null)
            return Error.NotFound("User.NotFound", "User not found.");

        var devices = user.Devices
            .OrderByDescending(d => d.Id == user.MainDeviceId)
            .ThenByDescending(d => d.RegisteredAt)
            .Select(d => new UserDeviceDto(
                d.Id,
                d.DeviceName,
                d.Platform,
                d.RegisteredAt,
                user.MainDeviceId == d.Id))
            .ToList();

        return devices;
    }
}
