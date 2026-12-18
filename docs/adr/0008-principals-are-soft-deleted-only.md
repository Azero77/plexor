# Principals are soft-deleted only

**Status:** accepted (2026-11-27). Supersedes ADR 0006's "no principal deletion" rule.

## Context

A hard-deleted principal breaks every existing assignment that references it:
`TenantUserPrincipalAssignmentRepository.cs:53-54` rehydrates via
`_principalRepository.GetById(assignment.PrincipalId)` and dereferences the result. Since the
plan→principal relation is now immutable and plans can outlive the principal's active use,
removing a principal must not strip permissions from students already enrolled.

## Decision

Add `IsDeleted` to the Principal entity/data model. Soft deletion is an explicit admin action;
it is never cascaded from plan removal or any other event. `GetById` keeps returning
soft-deleted principals so existing assignments continue to authorize. New assignments
(`AssignPrincipalToUserCommand`) and new plan creation reject soft-deleted principals, as does
the plan validity check in ADR 0007. A soft-deleted principal is never reused by another plan
(ADR 0007's unique index covers all rows).

## Consequences

- Old assignments keep working after a principal is retired; new enrollments under a plan
  referencing it fail until the admin replaces the principal by deleting and recreating the
  plan.
- Queries that must exclude retired principals cannot use a global filter on Principal,
  because assignment rehydration needs the row. Each write path checks the flag explicitly.
- Restoring a retired principal is out of scope; that would be a separate decision.
