# A live plan always has a principal; principals are never deleted

**Status:** superseded by ADR-0008 (2026-11-27)

## Context

`CoursePlan.PrincipalId` is a non-nullable `Guid` in the database
(`CoursePlanConfiguration.cs:22-23`), but neither `Course.AddPlan` nor `Course.UpdatePlan`
rejects `Guid.Empty`, so a plan can reference a principal that does not exist. Conversely,
there is no principal-deletion command in Identity at all — only
`PolicyRepository.Remove(Principal)` with no production callers. Plan removal is a soft delete
(`CoursePlan.MarkRemoved()`) that raises an availability event consumed only by Payments
(`database.md:448`: removed rows are retained for purchase history).

## Decision

A plan that exists has a real, non-empty principal. Reject `Guid.Empty` in `Course.AddPlan` and
`Course.UpdatePlan`; with ADR 0003, `AddPlan` always ensures the principal before persisting the
plan, so no new plan can exist without one. Dev rows already holding `Guid.Empty` are treated as
invalid and re-minted on the next plan update — no backfill migration.

No principal deletion is introduced. A removed plan keeps its principal row; access stops
because no new grants are issued for an unavailable plan. This is a deliberate no: adding a
deletion command, a guard against deleting a principal while a plan references it, or an
event-driven plan-removal cascade would create lifecycle machinery for a path nothing calls.

## Consequences

- Restoring a soft-deleted plan reuses its stable principal id (ADR 0003) with no re-mint.
- If a principal ever needs to be retired, it is a separate decision — it must account for
  live plans and for assignments already made under them.
