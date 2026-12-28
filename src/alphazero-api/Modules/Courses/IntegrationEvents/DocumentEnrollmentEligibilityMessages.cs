namespace AlphaZero.Modules.Courses.IntegrationEvents;

/// <summary>Documents asks Courses whether a student holds an active enrollment in any course referencing a private document.</summary>
public sealed record CheckActiveDocumentEnrollmentRequest(
    Guid TenantId,
    Guid UserId,
    Guid DocumentId);

/// <summary>A failed Courses lookup is distinct from "not enrolled" so Documents can fail closed.</summary>
public sealed record CheckActiveDocumentEnrollmentResponse(
    bool Succeeded,
    bool HasActiveEnrollment,
    string? ErrorCode = null);
