# Enrollment references a plan, not a principal

**Status:** accepted (2026-11-26)

## Context

Grant and revoke disagreed on which principal to assign: the redemption path published
`plan.PrincipalId`, while the grant path passed `null` for null-window plans. Fixing revoke
required knowing the plan at revocation time, but `Enrollment` carried no plan reference and
the enrollment key was `(StudentId, CourseId)`.

Two options were considered: persist the granted `CoursePlanPrincipalId` on `Enrollment`, or
reference only the plan. Persisting the principal couples Courses to an authorization identity
and freezes it on the enrollment; keying enrollments by `(student, course, plan)` would allow
one student to hold several plans in a course, which the MVP does not support
(`GLOSSARY.md`: one Course Plan per course in the MVP).

## Decision

Keep enrollment uniqueness at `(StudentId, CourseId)` — a student has at most one plan per
course. Add `CoursePlanId` to `Enrollment` through an additive column plus migration, and carry
that id through both sagas. Do **not** store the principal on the enrollment: the plan supplies
the principal at enrollment time, and a plan update never reassigns an existing enrollment.
`UpdatePlan.cs:74` already treats window edits as future-only; this makes that rule explicit.
Policy changes propagate by mutating the stable principal's managed policy in Identity, not by
swapping the principal an enrollment points at.

## Consequences

- Revoke carries `PlanId`; Identity recomputes the deterministic principal from
  `(tenantId, courseId, planId)`.
- Legacy enrollments with no plan have no principal to remove and are a no-op on revoke.
  No backfill is planned — nothing is deployed yet.
- Plan-to-plan principal swaps are out of scope by design; they would require reprovisioning
  active enrollments, which this decision deliberately avoids.
