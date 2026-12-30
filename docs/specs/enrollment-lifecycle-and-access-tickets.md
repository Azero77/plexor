# Enrollment Lifecycle, Audit Entries & Access Tickets Design

## 1. Overview & Context

This document describes the as-built architecture for course enrollment lifecycle management, transition auditing, capability-based access-window evaluation, and set-based worker processes implemented for issue #34 (plan: `spec-34/plans/enrollment-lifecycle-rework.plan.md`).

---

## 2. Enrollment Audit Table Convention

### Principles
- Transition who/when metadata lives in an append-only audit table (`"Courses"."EnrollmentAuditEntries"`), keeping the `Enrollment` aggregate free of read-boundary audit plumbing.
- Generic columns: `Id, TenantId, SubjectId, EventKind, ActorId, OccurredOn, Metadata (jsonb)`.
- **In-process writer**: MediatR domain event handlers stage `EnrollmentAuditEntry` rows on the shared scoped `AppDbContext`. The UnitOfWork publishes notification handlers before its single `SaveChangesAsync`, ensuring audit entries commit atomically with aggregate state changes in the same transaction (no bus or outbox dependency on write).
- **Projections**: Read queries (such as `GetEnrollment` and enrollment listings) query the latest audit entry per enrollment via correlated subqueries (`(SubjectId, OccurredOn DESC)` seek) to surface honest `LastStatusChangedOn` and `LastStatusChangedBy` fields without polluting aggregate domain state.

---

## 3. Access Tickets & Policy Operator Architecture

### Principal-per-Plan (Independent Pre-Created Principals)
- Before a course plan is added, Identity owns creating and attaching policies to an independent **role principal** (`POST /identity/principals` + managed-policy attach). The course plan stores an immutable `PrincipalId` reference and validates at creation time that the referenced principal exists and is not soft-deleted (ADR-0007 / ADR-0017 D2.3 — `AddPlan` does not auto-provision policies).
- The managed policy statement grants `courses:View` scoped to the course ARN, gated by the custom `AccessTicketValid` condition operator when an access window applies.
- Enrollments in both windowed and unlimited-window plans record `CoursePlanId` and are assigned the selected plan's `PrincipalId` (the legacy shared student template is retired; note that `00000000-0000-0000-0000-000000000001` is the `Student` template and `00000000-0000-0000-0000-000000000002` is the `Teacher` template in `PrincipalTemplates.json`).

### Access Ticket Minting (The Stateful Gate)
- Endpoint: `POST /courses/{courseId}/access-tickets`
- Protected by FastEndpoints IAM check: `AccessControl("courses:View", ...)`
- Stateful checks against the database:
  - If the student's enrollment is not found: `404 NotFound`
  - If the access window has already elapsed: marks the enrollment `Expired` (lazy expiry path b) and returns `409 Conflict` (`Enrollment.AccessWindowElapsed`)
  - If the enrollment is `Suspended` or `Expired`: returns `409 Conflict`
  - If the enrollment is `Active`: mints an HMAC-SHA256 capability ticket with dedicated secret (`AccessTicket:Secret`) and short TTL (**5–15 minutes** recommended for stateless cross-module checks; ADR-0017 D2.3), containing `(tid, uid, eid, exp, iat, windowStart, windowEnd)`.

### Video Playback Ticket Direct DB Enforcement (ADR-0020 / ADR-0017 D2.3)
- The legacy flat route `POST /courses/{CourseId}/sections/{SectionId}/items/{ItemId}/playback-ticket` is **retired** in favor of `POST /learn/courses/{CourseId}/resources/{ResourceId}/playback-ticket` (and anonymous `POST /learn/courses/{CourseId}/resources/{ResourceId}/preview/playback-ticket` for published preview videos).
- The `/learn` playback-ticket route does **not** accept or require a stateless `X-Access-Ticket`.
- Instead, it derives placement from `resourceId`, verifies active enrollment (`Enrollment.Status == Active` and within access window) and `courses:View` on `ResourceArn.ForLesson`, and mints a 120s HMAC-signed playback ticket (`Cache-Control: no-store`).

### Dormant `AccessTicketValid` Operator & Single Authoritative Assignment Clock (ADR-0021)
- `AccessTicketValid` / `X-Access-Ticket` code is **left dormant** (reserved for potential future offline mobile playback); no seeded policy uses it, and `PrincipalExpiredIntegrationEvent` / background enrollment expiry sweeps are retired.
- Time-bound access is enforced unconditionally by `TenantUserPrincipalAssignment.ExpiresAt` in Identity on every Tenant User evaluation (including after cache rehydration).
- `Enrollment.AccessExpiresOn` remains a read-only display/analytics column (analytics refresh checks `AccessExpiresOn <= UtcNow`). Renewal is handled by delete-and-recreate of the assignment.

---

## 5. Derived-from-Source Course Analytics

- Running counters are refreshed by a scheduled daily worker (`CourseAnalyticsRefreshWorker`) via a single set-based SQL UPSERT.
- Query filters `Status != 'Expired'` (Active, Suspended, Inactive students are included; Expired students are excluded).
- Per-row analytics decrements (`DecrementExpiredEnrollmentAsync`) are completely deleted, eliminating hundreds of round trips per expiry batch and preventing counter drift.
