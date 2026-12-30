using AlphaZero.Shared.Domain;

namespace AlphaZero.Modules.Courses.IntegrationEvents;

// Commands sent by the Saga
public record EnrollFromSagaCommand(
    Guid CorrelationId,
    Guid UserId,
    Guid CourseId,
    string Plan,
    ResourceArn Resource);

public record AssignRoleFromSagaCommand(
    Guid CorrelationId,
    Guid UserId,
    ResourceArn Course,
    Guid PrincipalId,
    DateTimeOffset? ExpiresAt = null);

// Events published by consumers to notify the Saga
public record EnrolledFromSagaEvent(Guid CorrelationId, Guid PrincipalId, DateTimeOffset? ExpiresAt = null);
public record RoleAssignedFromSagaEvent(Guid CorrelationId);

// Failure events
public record EnrollmentFailedEvent(Guid CorrelationId, string Reason);
public record RoleAssignmentFailedEvent(Guid CorrelationId, string Reason);

// --- Revocation Saga Messages ---

// Commands
public record RevokeEnrollmentFromSagaCommand(
    Guid CorrelationId,
    Guid UserId,
    Guid CourseId);

public record RemoveRoleFromSagaCommand(
    Guid CorrelationId,
    Guid UserId,
    ResourceArn Course,
    Guid? PrincipalId = null);

// Events
public record EnrollmentRevokedFromSagaEvent(Guid CorrelationId, Guid? PrincipalId = null);
public record RoleRemovedFromSagaEvent(Guid CorrelationId);

// Failures
public record EnrollmentRevocationFailedEvent(Guid CorrelationId, string Reason);
public record RoleRemovalFailedEvent(Guid CorrelationId, string Reason);
