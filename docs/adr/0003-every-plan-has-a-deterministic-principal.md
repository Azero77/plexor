# Every plan has a deterministic principal; the shared student template is retired

**Status:** superseded by ADR-0007 (2026-11-27). Supersedes the shared-template rule in
`docs/specs/enrollment-lifecycle-and-access-tickets.md:24` and
`docs/Identity/how-to/integrate-in-module.md:52`; those documents are to be amended, but were
not edited during the decision session.

## Context

The ratified architecture reserved the shared template `...100000000002` for
null-window ("unlimited") enrollments. Grant passed `null` for those plans and
`EnrollmentCreatedIntegrationEventConsumer.cs:39-40` substituted the template, while
`CourseRedemptionSaga` published `plan.PrincipalId` unconditionally. The null window is a
property of the *plan*, not of the identity — there is no separate class of "unlimited
principal". The user explicitly approved amending the ratified spec to remove the template.

## Decision

Every course plan — with or without `AccessWindowDays` — gets a principal derived by
`CoursePlanPrincipalFacts` from `(tenantId, courseId, planId)`. `WindowDays` continues to
govern access expiry; it does not choose a principal. Remove the caller-supplied principal
path in `AddPlan.cs:66` and the principal swap in `UpdatePlan.cs:80`, and remove the
`null`/template branches in `GrantCourseAccess.cs:152-154`,
`EnrollmentCreatedIntegrationEventConsumer.cs:39-40` and
`EnrollStudentFromSagaConsumer.cs:36-37`. The redemption saga's unconditional
`plan.PrincipalId` publish becomes correct as-is.

The relation is exactly one plan to one principal. `CoursePlan.PrincipalId` is immutable once
the plan is created, and nobody chooses the GUID: Identity derives it, API clients may no
longer supply it, and `CoursePlan.PrincipalId` is an opaque stored reference returned by
Identity rather than a value the plan or principal owns.

## Consequences

- A plan's principal can no longer be swapped by configuration; changing access policy means
  editing the managed policy of the stable principal in Identity, which takes effect for all
  enrolled students automatically.
- Already-assigned enrollments keep their principal; this is compatible with ADR 0002's
  "never reassign on plan update" rule.
- The template GUID remains only in legacy/test references until those are cleaned up.
