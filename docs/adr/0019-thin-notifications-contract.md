# Thin Notifications module contract (email-only MVP, pluggable channels)

**Status:** accepted (2026-12-27)

## Context

Per ADR-0016 (P4), Notifications is a thin module with **no Clean Architecture**, no domain logic, no aggregates, no repositories, no DbContext, and **no `/notifications` HTTP endpoints in MVP**. Outbound delivery runs from MassTransit integration event handlers only. The user also requires the dispatch seam to make future mobile push channels (Android/FCM, iOS/APNs) fast to plug in later.

## Decisions

### D4.1 — Event matrix, pluggable channels, recipient lookup & retry semantics (Option A)

- **Pluggable channel seam (still thin, zero DB):**
  - Handlers depend on a minimal `INotificationDispatcher` that fans out to registered `INotificationChannel` implementations (no Domain/Application/Infrastructure layers).
  - MVP registers **only** `EmailNotificationChannel` (backed by `ResendEmailSender : IEmailSender` using `EmailSettings:ResendApiKey`).
  - Future Android (FCM) / iOS (APNs) delivery plugs in by registering additional `INotificationChannel` implementations without rewriting event handlers.

- **MVP integration event matrix:**
  | Event | Recipient | Purpose | MVP Status |
  |---|---|---|---|
  | `AssessmentGradingCompletedIntegrationEvent` | Student (`TenantUser`) | Quiz graded — score + pass/fail | **In MVP** |
  | `CourseApprovedIntegrationEvent` | Course submitter / owner | Course approved | **In MVP** |
  | `CourseRejectedIntegrationEvent` | Course submitter / owner | Course rejected + persisted `RejectionReason` (D0.8) | **In MVP** |
  | `AssessmentSubmissionSubmittedIntegrationEvent` | Teacher(s) | Student submitted an exam | **Deferred** (avoid spam under MCQ auto-grading, P2) |
  | Student asks a lesson question | Teacher / worker | Community Q&A | **Deferred** with Community (P3) |
  | Auth / password emails | Global/`TenantUser` | Password reset, verification | **Keycloak-owned** (P1) |

- **Recipient email resolution (no email column mirrored on `TenantUser`):**
  - **Students (`TenantUser`):** Keycloak remains the single source of truth for `GlobalUser` email (P1/D1.2). Notifications resolves email via a short-TTL cached Keycloak Admin lookup by `GlobalUserId` when `RecipientEmail` is not already supplied on the event payload — avoiding stale email drift across `TenantUser` rows.
  - **Staff (`PrincipalType.User`):** If an event provides no `RecipientEmail` and no email exists on the principal, skip sending gracefully with a structured warning log (optional `Principal.Email` deferred).

- **Tenant context & branding:**
  - Every event carries `TenantId`. Email templates pull cached Academy display name / `logoUrl` / `primaryColor` from `Tenants` lookup (D0.7), falling back to Platform branding on lookup failure.

- **Retry, dead-letter & stateless idempotency:**
  - MassTransit consumer retry policy with exponential backoff (e.g., 3 retries: `5s`, `30s`, `2m`) → dead-letter/error queue on exhaustion.
  - Pass the event `EventId`/`CorrelationId` as Resend's **`Idempotency-Key`** header to prevent duplicate emails across retries without needing a Notifications DB table.
  - Never log `EmailSettings:ResendApiKey` or full email bodies.
