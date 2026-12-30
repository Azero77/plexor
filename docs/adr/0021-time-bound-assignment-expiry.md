# Time-bound access belongs to `TenantUserPrincipalAssignment`

**Status:** accepted (2026-12-30). Amends ADR-0017 (D2.3 access-ticket wording).

## Context

`Principal` is a reusable IAM template created independently of any `CoursePlan` (ADR-0007), and Identity knows nothing about `CoursePlan.AccessWindowDays`. Previously, access expiry lived in two competing places: `Enrollment.AccessExpiresOn` (swept hourly by `EnrollmentExpiryWorker`) and the stateless `X-Access-Ticket` / `AccessTicketValid` condition operator (the only emission site for `PrincipalExpiredIntegrationEvent`, which also sent `PrincipalId = null` for `TenantUser`). Neither generalized cleanly to timed grants or free trials from other modules (Library, Payments), and `CachingTenantUserPrincipalAssignmentRepository` cached user assignments for 30 minutes without overriding `Update`.

## Decision

- **Single authoritative clock on the assignment:** Add nullable `DateTimeOffset? ExpiresAt` to `TenantUserPrincipalAssignment` (`null` = unlimited). `Principal` gets no `windowDays` property and remains decoupled from `CoursePlan`.
- **Grant source freezes expiry:** When granting access, the owning module computes `ExpiresAt` and passes it to Identity:
  - Courses computes `ExpiresAt` from `CoursePlan.AccessWindowDays` at grant time and includes it on `EnrollmentCreatedIntegrationEvent` (and `AssignRoleFromSagaCommand`). Later plan edits are future-only.
  - Other modules (Library, Payments, etc.) supply their own frozen `ExpiresAt` on `AssignPrincipalToUserCommand(..., DateTimeOffset? ExpiresAt = null)`.
- **Mandatory O(1) evaluation in Identity:** `TenantUserAuthorizationStrategy` unconditionally enforces `assignment.ExpiresAt is null || clock.UtcNow < assignment.ExpiresAt` on every `TenantUser` evaluation after loading from DB or cache (zero extra queries). Expose `AssignmentExpiresAt` on `AuthorizationContext` so policies/conditions may also reference it explicitly, but omitting a condition cannot silently make a bounded assignment unlimited.
- **Renewal via delete-and-recreate:** On re-grant/renewal with the existing `(TenantUserId, PrincipalId, Resource)` unique index, `AssignPrincipalToUserCommand` removes the existing assignment row and creates a new one with the new `TimeCreated` and `ExpiresAt`. (`TenantPrincipalAssignments` has zero incoming foreign keys in Identity's schema, so deletion has no DB cascade side effects, and `Remove` + `Add` evict `user_assignments:{tenantUserId}` automatically.)
- **Cache safety:** `CachingTenantUserPrincipalAssignmentRepository` re-checks `ExpiresAt` against `clock.UtcNow` on every evaluation after rehydration — never trusting the 30-minute cache TTL for expiry.
- **No expiry event coupling or background sweep:** Identity does not emit `PrincipalExpiredIntegrationEvent` for assignment expiry and does not run an `AssignmentExpiryWorker`. Because `Enrollment.Status` is not flipped by an expiry event, retire `EnrollmentExpiryWorker` as well: keep `Enrollment.AccessExpiresOn` strictly as a **read-only display/analytics column** written from the same frozen timestamp at grant time (never consulted as an authorization gate), and compute expired status from `AccessExpiresOn <= UtcNow` in analytics and read projections.
  - Note: `Courses.Enrollements` already has composite index `(Status, AccessExpiresOn)` (`EnrollmentConfiguration.cs:23`); add/confirm a suitable index if analytics queries filter by `AccessExpiresOn` without `Status`.
- **`AccessTicketValid` / `X-Access-Ticket`:** Obsolete for online course access. Leave the existing code dormant (do not wire it into online flows) in case offline mobile playback needs it later.

## Consequences

- One authorization gate (Identity) and zero drifting clocks or expiry-event storms (avoiding the 5-minute EF outbox delay on read-only requests in `IdentityModule.ConfigureModuleBus`).
- Any module can grant timed role assignments without coupling Identity to `CoursePlan`.
- `Principal` remains fully fixed and reusable across tenants and plans per ADR-0007.
- `SelectActiveAssignment`'s single-row selection behavior is unchanged (deferred out of scope).
