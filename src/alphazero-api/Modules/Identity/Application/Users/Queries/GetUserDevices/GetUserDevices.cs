using AlphaZero.Modules.Identity.Domain.Models;
using AlphaZero.Shared.Application;
using ErrorOr;
using MediatR;

namespace AlphaZero.Modules.Identity.Application.Users.Queries.GetUserDevices;

public record UserDeviceDto(
    Guid Id,
    string DeviceName,
    DevicePlatform Platform,
    DateTime RegisteredAt,
    bool IsMainDevice);

public interface IUserDeviceQueryService
{
    Task<ErrorOr<IReadOnlyList<UserDeviceDto>>> GetByTenantUserIdAsync(Guid tenantUserId, CancellationToken cancellationToken = default);
}

public record GetUserDevicesQuery(Guid TenantUserId) : IQuery<IReadOnlyList<UserDeviceDto>>;

public sealed class GetUserDevicesQueryHandler(
    IUserDeviceQueryService queryService) : IRequestHandler<GetUserDevicesQuery, ErrorOr<IReadOnlyList<UserDeviceDto>>>
{
    public Task<ErrorOr<IReadOnlyList<UserDeviceDto>>> Handle(GetUserDevicesQuery request, CancellationToken cancellationToken)
        => queryService.GetByTenantUserIdAsync(request.TenantUserId, cancellationToken);
}
