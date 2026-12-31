using MediatR;

namespace AlphaZero.Modules.Assessments.IntegrationEvents;

public record AssessmentExistsQuery(Guid AssessmentId, Guid TenantId) : IRequest<AssessmentExistsResponse>;

public record AssessmentExistsResponse(
    bool Exists,
    string? Title = null,
    string? Type = null);

public record AssessmentNotFoundResponse(Guid AssessmentId);
