# Principal removal is scoped to the exact assignment

**Status:** accepted (2026-11-26)

## Context

`RemovePrincipalFromUserCommand` carries a `PrincipalId`, but
`RemovePrincipalFromUser.cs:21-31` ignores it and removes the active assignment by
`(TenantUserId, ResourceArn)`. That is currently harmless because the revoke path hardcodes
the shared template GUID and the lookup discards it anyway. Once revoke carries the real
per-plan principal (ADR 0002/0003), leaving the GUID ignored would make the message field a
lie and would remove the wrong assignment wherever an account holds more than one assignment
on a course resource.

## Decision

Scope the removal to `(tenantUserId, resourceArn, principalId)` in the handler and in
`IPolicyRepository` / `TenantUserPrincipalAssignmentRepository`. Only that exact assignment
is removed; other assignments for the same user and ARN are left intact.

## Consequences

- Pre-plan enrollments have no stored principal; their revoke is a no-op rather than a
  fallback removal by `(user, ARN)`.
- If two principals are ever assigned on the same course ARN, revoke removes only the one
  named by the command instead of an arbitrary active assignment.
