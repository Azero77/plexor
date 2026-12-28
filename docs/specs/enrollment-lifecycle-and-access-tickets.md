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

### Video Playback Ticket Direct DB Enforcement (ADR-0017 D2.3)
- `POST /courses/{CourseId}/sections/{SectionId}/items/{ItemId}/playback-ticket` does **not** accept or require a stateless `X-Access-Ticket` (because a course-wide stateless ticket would let a canceled/refunded user script-mint fresh single-video CDN cookies until ticket expiry).
- Instead, it enforces `courses:View` **plus** one indexed direct DB lookup on `(TenantId, UserId, CourseId)` confirming `Enrollment.Status == Active` and within access window (`AccessExpiresOn == null || AccessExpiresOn > UtcNow`) for students. Staff holding `courses:Edit` or `courses:Approve` may preview without enrollment.
- Route `SectionId` and `ItemId` are validated against the requested `ResourceId` (`404` on mismatch).
- Un-enrolled students receive `403 Enrollment.Required`; suspended, expired, inactive, or access-window-elapsed students receive `409 Conflict` immediately even if holding an unexpired `X-Access-Ticket`.

### Stateless Edge Evaluation (`AccessTicketValid` Operator)
- Reserved for future short-TTL (5–15 min) stateless cross-module checks via the `X-Access-Ticket` HTTP header.
- Evaluator runs in Identity without database queries:
  - Validates HMAC signature and ticket expiration (`exp`).
  - Verifies actor binding (`uid == context.Id`, `tid == context.TenantId`).
  - Evaluates whether current time falls within `[windowStart, windowEnd]`.
- If the ticket window is elapsed, raises `PrincipalExpiredIntegrationEvent` (Identity's first cross-module event), consumed idempotently by Courses to transition the enrollment to `Expired`.

---

## 4. Triple Expiry Architecture

1. **Path A (Condition-driven):** The `AccessTicketValid` operator detects an expired window during request authorization and publishes `PrincipalExpiredIntegrationEvent`. Courses consumes the event idempotently and transitions the enrollment via `MarkExpired()`.
2. **Path B (Stateful mint gate):** When a student requests a new ticket at `POST /courses/{courseId}/access-tickets`, Courses checks `AccessExpiresOn <= UtcNow`. If elapsed, it transitions the enrollment to `Expired` and rejects the mint request with `409 Conflict`.
3. **Path C (Set-based sweep backstop):** A scheduled background worker (`EnrollmentExpiryWorker`) runs a single atomic PostgreSQL UPDATE with an SQL-encoded guard (`Status = 'Active' AND "AccessExpiresOn" <= @now RETURNING ...`) that updates enrollments, inserts audit rows via CTE, and bulk-publishes `EnrollmentExpiredIntegrationEvent`s without aggregate loads or N+1 queries.

---

## 5. Derived-from-Source Course Analytics

- Running counters are refreshed by a scheduled daily worker (`CourseAnalyticsRefreshWorker`) via a single set-based SQL UPSERT.
- Query filters `Status != 'Expired'` (Active, Suspended, Inactive students are included; Expired students are excluded).
- Per-row analytics decrements (`DecrementExpiredEnrollmentAsync`) are completely deleted, eliminating hundreds of round trips per expiry batch and preventing counter drift.
