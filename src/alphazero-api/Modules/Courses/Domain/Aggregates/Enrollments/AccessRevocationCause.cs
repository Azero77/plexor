namespace AlphaZero.Modules.Courses.Domain.Aggregates.Enrollments;

/// <summary>Immutable source facts that explain why access was revoked.</summary>
public sealed record AccessRevocationCause(
    string CauseType,
    Guid CauseId,
    Guid AuditReference);
