# Notifications Module — Endpoints & Event Surface

**Status:** Implemented thin module at `src/alphazero-api/Modules/Notifications/` (`AlphaZero.Modules.Notifications`, single project — ADR-0016 P4, ADR-0019 D4.1).

## Architecture decision

No Clean Architecture layers for this module: there is **no domain logic**, no aggregates, no `DbContext`, and no repositories. The module is a thin single-project set of **MassTransit integration event consumers** plus a pluggable outbound notification seam (`NotificationsModule : AppModule`, discovered dynamically by `Program.cs`).

Pluggable channel seam:
- `INotificationDispatcher` fans out `NotificationMessage` to all registered `INotificationChannel` implementations.
- MVP registers **only** `EmailNotificationChannel`, backed by `ResendEmailSender : IEmailSender` using `EmailSettings:ResendApiKey`.
- Future Android (FCM) and iOS (APNs) delivery can plug in by registering additional `INotificationChannel` implementations without modifying any event consumer.

Note: `src/alphazero-api/AlphaZero.Shared/Application/IEmailSender.cs` remains an unused legacy stub; the thin module owns its typed `AlphaZero.Modules.Notifications.IEmailSender` contract. `EmailSettings:ResendApiKey` is configured in `src/alphazero-api/aspire/AlphaZero.AppHost/AppHost.cs` and passed to Keycloak (`RESEND_API_KEY`); Keycloak owns global/`TenantUser` auth emails.

## HTTP endpoints

**None in the MVP.** There is no `/notifications` inbox, mark-read, preference, or push-token route: delivery is outbound email only. Enforced by `NotificationsArchitectureTests`.

## Integration event handlers (non-HTTP)

| Trigger event / source | Recipient | Email purpose | MVP status |
|---|---|---|---|
| `AssessmentGradingCompletedIntegrationEvent` (`src/alphazero-api/Modules/Assessments/IntegrationEvents/AssessmentGradingCompletedIntegrationEvent.cs`) | Student (`TenantUser`) | Exam graded, pass/fail + score | **Implemented** (`AssessmentGradingCompletedConsumer`) |
| `CourseApprovedIntegrationEvent` (`src/alphazero-api/Modules/Courses/IntegrationEvents/CourseApprovedIntegrationEvent.cs`, emitted on `PATCH /courses/{CourseId}/approve`) | Course submitter / owner | Course approved | **Implemented** (`CourseApprovedConsumer`) |
| `CourseRejectedIntegrationEvent` (`src/alphazero-api/Modules/Courses/IntegrationEvents/CourseRejectedIntegrationEvent.cs`, emitted on `PATCH /courses/{CourseId}/reject`) | Course submitter / owner | Course rejected + persisted `RejectionReason` (D0.8) | **Implemented** (`CourseRejectedConsumer`) |
| `AssessmentSubmissionSubmittedIntegrationEvent` | Teacher(s) for the assessment's course | Student submitted an exam | **Deferred** (avoid spam under MCQ auto-grading, P2 / D4.1) |
| Student asks a lesson question | Teacher / course worker | New community question | **Deferred** with Community module (P3) |

## Recipient resolution, tenant branding & tenancy

- No `AccessControl` metadata or managed policy actions: no HTTP surface to protect.
- **No `Email` column mirrored on `TenantUser` or `Principal` (D4.1).**
  - `RecipientEmailResolver` queries Identity via MassTransit request-response `GetTenantUserIdentityRequest` (`GetTenantUserIdentityRequestHandler` in Identity) to map `StudentId` / `SubmitterId` → Keycloak `GlobalUserId` (`TenantUser.IdentityId`).
  - `KeycloakUserEmailLookup` resolves the email from Keycloak Admin API with a short-TTL in-memory cache (`KeycloakAdmin:CacheTtlSeconds`, default `300s`).
  - For local `PrincipalType.User` staff without an email, consumers skip sending gracefully with a structured warning log.
- **Tenant branding:** `TenantBrandingLookup` queries Tenants via MassTransit request-response `GetTenantBrandingRequest` (`GetTenantBrandingRequestHandler` in Tenants), caches Academy `Name`, `LogoUrl`, and `PrimaryColor` for 15 minutes, and falls back to Platform branding (`AlphaZero`, `#111827`) on lookup failure or miss.
- **HTML safety:** templates HTML-encode dynamic values (course titles, rejection reasons, branding fields).

## Retry, dead-letter & stateless idempotency

- Consumer definitions (`*ConsumerDefinition`) configure MassTransit exponential backoff retry intervals: **`5s`, `30s`, `2m`** → error/DLQ on exhaustion.
- `ResendEmailSender` passes `EventId` as the Resend **`Idempotency-Key`** HTTP header to prevent duplicate emails across retries without a Notifications database table.
- Never logs `EmailSettings:ResendApiKey`, `Authorization` headers, or full email bodies.

## Related MVP scope decisions

- **Community module deferred (P3):** no lesson threads, verified answers, moderation, or Public Square; defers the "student asks a question" email trigger.
- **Manual teacher grading deferred (P2):** Assessments are MCQ-only and auto-graded on `POST /assessments/submissions/{SubmissionId}/submit`; `POST /assessments/submissions/{id}/grade` is deferred.
- **Password reset boundary (P1):** `POST /identity/users/{userId}/reset-password` (implemented in T04) applies only to local `PrincipalType.User` principals; Keycloak manages global/`TenantUser` auth and password emails.
