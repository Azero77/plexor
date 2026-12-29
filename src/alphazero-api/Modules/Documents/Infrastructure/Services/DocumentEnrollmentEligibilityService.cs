using AlphaZero.Modules.Courses.IntegrationEvents;
using AlphaZero.Modules.Documents.Application.Services;
using MassTransit;

namespace AlphaZero.Modules.Documents.Infrastructure.Services;

public sealed class DocumentEnrollmentEligibilityService(IBus bus) : IDocumentEnrollmentEligibilityService
{
    public async Task<bool> HasActiveEnrollmentAsync(Guid tenantId, Guid userId, Guid documentId, CancellationToken ct = default)
    {
        var client = bus.CreateRequestClient<CheckActiveDocumentEnrollmentRequest>(TimeSpan.FromSeconds(10));
        var response = await client.GetResponse<CheckActiveDocumentEnrollmentResponse>(
            new CheckActiveDocumentEnrollmentRequest(tenantId, userId, documentId),
            ct);

        return response.Message.Succeeded && response.Message.HasActiveEnrollment;
    }
}
