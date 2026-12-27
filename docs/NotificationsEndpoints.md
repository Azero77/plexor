# Notifications Module — Endpoints & Event Surface

**Status:** Planned thin module — not yet present in `src/alphazero-api/Modules`. Recorded here so endpoint/journey reviews use the MVP scope.

## Architecture decision

No Clean Architecture layers for this module: there is **no domain logic**, no aggregates, no DbContext, and no repositories. The module is a thin set of **integration event handlers** that send outbound email. Keep it to handlers + an email delivery adapter; do not add Domain/Application/Infrastructure slices.

Email delivery seam already in the repo:
- `src/alphazero-api/AlphaZero.Shared/Application/IEmailSender.cs` (currently a stub).
- `EmailSettings:ResendApiKey` is configured in `src/alphazero-api/aspire/AlphaZero.AppHost/AppHost.cs` and passed to Keycloak (`RESEND_API_KEY`); Keycloak currently owns global/TenantUser auth emails.

## HTTP endpoints

**None in the MVP.** There is no `/notifications` inbox, mark-read, preference, or push-token route: delivery is outbound email only. Do not add authenticated notification read endpoints for the MVP journey.

## Integration event handlers (non-HTTP)

| Trigger event / source | Recipient | Email purpose | MVP status |
|---|---|---|---|
| `AssessmentGradingCompletedIntegrationEvent` (`src/alphazero-api/Modules/Assessments/IntegrationEvents/AssessmentGradingCompletedIntegrationEvent.cs`, emitted from `AssessmentGradingCompletedDomainEventHandler`) | Student | Exam graded, pass/fail + score | Planned |
| `AssessmentSubmissionSubmittedDomainEvent` (`AssessmentSubmissionSubmittedDomainEvent` in Assessments) | Teacher(s) for the assessment's course | A student submitted an exam | Planned (requires submission creation path) |
| Course approved / rejected events (`PATCH /courses/{CourseId}/approve`, `PATCH /courses/{CourseId}/reject`) | Course worker / course manager | Course review outcome | Planned |
| Student asks a lesson question | Teacher / course worker | New community question | **Deferred** with Community module |

## Auth, permissions, and tenancy

- No `AccessControl` metadata or managed policy actions: no HTTP surface to protect.
- Handlers resolve recipient email from the integration event (or via Identity/Keycloak lookup when only a user ID is present) and stamp tenant context from the event payload.
- Never log or return email provider API keys; use `EmailSettings:ResendApiKey` via configuration only.

## Related MVP scope decisions

- **Community module deferred:** no lesson threads, verified answers, moderation, or Public Square; this also defers the "student asks a question" email trigger above.
- **Manual teacher grading deferred:** Assessments are MCQ-only and auto-graded on `POST /assessments/submissions/{SubmissionId}/submit`; `POST /assessments/submissions/{id}/grade` is deferred.
- **Password reset boundary:** `POST /identity/users/{userId}/reset-password` (planned) applies only to local `PrincipalType.User` principals; Keycloak manages global/TenantUser auth and password emails.
