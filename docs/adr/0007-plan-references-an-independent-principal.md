# A plan references an independent principal chosen at creation

**Status:** accepted (2026-11-27). Supersedes ADR 0003. Requires amending the ratified
`plans/payments/design.md:476` ("preserve … Identity principal ensure") and
`docs/specs/enrollment-lifecycle-and-access-tickets.md:24`; those documents are not edited here.

## Context

ADR 0003 made the principal a deterministic projection of `(tenantId, courseId, planId)` owned
by Identity. That couples Identity's principal to Courses' plan and removes the academy's
ability to configure a plan with a principal of its choosing. The user reversed that decision:
the principal must know nothing about plans, and a plan should simply hold a reference to a
principal that was created first. Enrollment grants permissions by assigning that principal to
the student (`TenantUserPrincipalAssignment`).

## Decision

The principal is created independently, before the plan, using the existing
`POST /identity/principals` endpoint plus a managed-policy attach call. Identity generates the
GUID; API clients do not supply it. A plan stores `PrincipalId` as an opaque reference chosen
from the already-created principals. `CoursePlanPrincipalFacts`, `EnsurePlanPrincipalAsync`
and the ensure calls in `AddPlan.cs:60`, `UpdatePlan.cs:64` and `GrantCourseAccess.cs:134` are
removed from the plan path. Plan creation validates only that the referenced principal exists
and is not soft-deleted; its policy is owned by Identity and trusted.

A plan's `PrincipalId` is immutable. One principal may not be shared by two plans: a unique
index on `CoursePlan.PrincipalId` covers all rows, including removed plans. Changing a plan's
principal means deleting the plan and creating a new one with a new principal — never editing
the reference. Revocation reads the immutable principal from the plan (including a removed
plan) via the `CoursePlanId` on the enrollment, and Identity removes the exact
`(user, resourceArn, principalId)` assignment per ADR 0005.

## Consequences

- Identity has no plan-derived ids and no plan knowledge; the plan→principal relation exists
  only in Courses.
- A missing or soft-deleted principal blocks plan creation and new enrollment assignment, but
  does not invalidate existing assignments.
- ADR 0002 still holds: enrollment stores `CoursePlanId`, not the principal GUID.
- Implementers must amend the ratified design/spec documents listed above; this ADR records
  the approved decision, not the doc edits.
