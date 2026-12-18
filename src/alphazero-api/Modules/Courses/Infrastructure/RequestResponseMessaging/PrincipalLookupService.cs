using AlphaZero.Modules.Courses.Application.Services;
using AlphaZero.Modules.Identity.IntegrationEvents;
using ErrorOr;
using MassTransit;

namespace AlphaZero.Modules.Courses.Infrastructure.RequestResponseMessaging;

public class PrincipalLookupService : IPrincipalLookupService
{
    private readonly IRequestClient<GetPrincipalStatusRequest> _requestClient;

    public PrincipalLookupService(IBus moduleBus)
    {
        _requestClient = moduleBus.CreateRequestClient<GetPrincipalStatusRequest>();
    }

    public async Task<ErrorOr<PrincipalStatusResult>> GetPrincipalStatusAsync(
        Guid principalId,
        Guid tenantId,
        CancellationToken cancellationToken = default)
    {
        var response = await _requestClient.GetResponse<PrincipalStatusResponse>(
            new GetPrincipalStatusRequest(principalId, tenantId),
            cancellationToken);

        var msg = response.Message;
        return new PrincipalStatusResult(msg.PrincipalId, msg.Exists, msg.IsDeleted, msg.TenantId);
    }
}
