# MVP scope boundaries and deferred capabilities

**Status:** accepted (2026-12-26) — living ledger updated during `/grill-with-docs`

## Context

`docs/UserStories.md` and `docs/PRD.md` describe the full product vision across Students, Teachers, Course Workers, Course Managers, Tenant Admins, Tenants Managers, Library Teams, and Support. Several stories have no backing modules or endpoints yet, and implementing all of them before finalizing `docs/{Module}Endpoints.md` would block MVP delivery. This ADR records which capabilities are explicitly **in MVP** versus **deferred** so endpoint specs and implementation tickets share one contract.

## Pre-locked boundaries

| # | Area | Decision |
|---|---|---|
| P1 | Auth & passwords | Global/`TenantUser` authentication (including student/staff passwords and password emails) is owned by Keycloak. Planned `POST /identity/users/{userId}/reset-password` applies only to local `PrincipalType.User` principals; managed `PrincipalType.Role` principals are excluded. |
| P2 | Assessments grading | Assessments are MCQ-only in MVP with auto-grading on submit. `POST /assessments/submissions/{id}/grade` and teacher manual grading (including handwritten/voice/video review) are deferred. |
| P3 | Community | Community module (lesson threads, verified answers, moderation, Public Square) is deferred from MVP. |
| P4 | Notifications | Notifications is a thin module: no Clean Architecture, no domain logic/aggregates/repositories. Outbound email via integration event handlers only; no `/notifications` HTTP endpoints in MVP. |

## Round 0 Decisions

### D0.1 — Video watch-progress sync, 80% gate, and drop-off analytics: **Deferred (Option C)**
- MVP tracks lesson completion strictly via the existing `VARBIT` bitmask (`POST /courses/enrollments/{EnrollmentId}/complete`).
- No server-side video watch-position sync endpoint, no ≥80% watch + quiz-pass completion gate, and no lesson drop-off/abandonment analytics in MVP.
- Per-item completion count/percentage in `GET /courses/{CourseId}/analytics` remains the available MVP metric. Resume position, if desired by clients, is client-local.

### D0.2 — Tenant leaderboard & gamification: **Deferred (Option A)**
- No points model, badges, or `/leaderboard` endpoint in MVP.

### D0.3 — "At-Risk" (inactive) students & activity tracking: **Deferred (Option A)**
- No `LastLoginAt` / `LastActivityAt` tracking and no `inactiveDays` / at-risk filter on `GET /courses/{CourseId}/students` in MVP.

### D0.4 — Bulk / batch upload endpoints (Video & Documents): **Deferred (Option A)**
- No `/upload/batch` endpoints in MVP. Workers upload multiple assets by calling existing single-file `POST /api/video-uploading/upload` and `POST /api/documents/upload` per file (direct-to-S3 pre-signed URLs).

### D0.5 — `Grade` entity / taxonomy: **Deferred (Option A)**
- No `Grade` entity or `/courses/grades` endpoints in MVP. Academies use `Subject` (encoding grade level in `Subject.Name` if desired).

### D0.6 — Global Health "God-view" dashboard (`/tenants/stats`): **Deferred (Option A)**
- No cross-tenant usage/storage/active-users aggregation endpoint in MVP. Platform operators use Payments analytics (`payments:ViewPlatformAnalytics`) for revenue and infrastructure observability for health/storage.

### D0.7 — White-label "themes" & branding asset upload: **Existing branding only (Option A)**
- MVP defines tenant "theme" as the existing `primaryColor`, `secondaryColor`, `logoUrl`, `darkModeLogoUrl`, and `faviconUrl` fields (absolute HTTP/HTTPS URLs). No extra design-token schema or dedicated Tenants upload endpoint in MVP.

### D0.8 — Course-level QA review only (no per-asset review): **Option A**
- MVP uses course-level QA (`PATCH /courses/{CourseId}/review|approve|reject|publish`).
- `Course.Reject(reason)` must persist `RejectionReason` and `RejectedOn` and expose them on course reads; `GET /courses` adds a `status` query filter for the review queue.
- Per-asset editorial `ReviewStatus` on videos/documents/pool assets is deferred past MVP.

### D0.9 — Assessment question types: **Strict MCQ-only (Option A)**
- Reinforces P2: only `MCQ` assessments/questions are supported in MVP.
- `Handwritten` and `Hybrid` assessment types are rejected with `400` at the API boundary (no `NotImplementedException` 500s).
- `TrueFalse` enum/resolver is deferred (clients represent T/F as 2-option MCQs); LaTeX/math formatting remains opaque client-rendered `renderData`.

### D0.10 — Assessment lifecycle & exam authority: **Direct publish with permission split (Option A)**
- MVP keeps `AssessmentStatus` as `Draft | Published | Archived` (no `UnderReview` / `Approved` sub-workflow).
- Expose `PUT /assessments/{Id}`, `PATCH /assessments/{Id}/publish`, and `PATCH /assessments/{Id}/archive`.
- `CourseWorker` may draft (`assessments:Create`/`Edit`), while only `Teacher` and `TenantCourseManager` receive `assessments:Publish` / `assessments:Archive`.

### D0.11 — Library Worker POS code generation: **Zero-trust POS, drop Worker minting (Option A)**
- Workers have zero code-generation rights in MVP; only `LibraryManager` mints codes (`library:GenerateCodes`).
- `LibraryWorkerAccess` must not hold `library:GenerateCodes` (or distribute/void rights; exact permission split locked in Round 3).

### D0.12 — Tenant Admin financial oversight: **Minimal composition (Option A)**
- No cross-module `/tenants/{Id}/summary` endpoint in MVP.
- Grant `payments:ViewAnalytics` to `TenantAdminAccess` (online revenue), keep `GET /library/analytics/revenue` (offline code revenue), and add lightweight tenant-scoped `GET /courses/analytics/tenant` (enrollment totals by status + course count). Frontend composes them without blending currencies/providers.

## Consequences

- `docs/CoursesEndpoints.md` and `docs/VideoUploadingEndpoints.md` will not add watch-progress or drop-off endpoints for MVP.
- `docs/specs/course-builder-and-lifecycle.md` §7.1 (≥80% + quiz-pass completion gate) is deferred past MVP.
