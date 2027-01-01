# IAM principal bootstrap, security, and authorization boundaries

**Status:** accepted (2026-12-27)

## Context

AlphaZero's Identity module models two distinct security actors (matching the AWS IAM model):
1. **IAM Principals (`PrincipalType.User`, non-null `PrincipalScope`)** — created via `POST /identity/principals`, authenticate via `POST /identity/auth/login-principal`, and evaluate permissions from attached inline/managed policies bounded by `PrincipalScope`.
2. **Global/`TenantUser` identities (Keycloak)** — authenticate via Keycloak and exchange their external JWT via `POST /identity/auth/exchange-tenant-token`. Their permissions come from `TenantUserPrincipalAssignment` rows referencing managed `PrincipalType.Role` templates (`PrincipalScope == null`, `IsManaged == true`, cannot log in directly).

Per ADR-0016 P1, Keycloak owns Global/`TenantUser` authentication and passwords; Identity's local password surface applies only to `PrincipalType.User` principals.

## Decisions

### D1.1 — First Tenant Admin & platform operator bootstrap (AWS IAM model)
- **First Tenant Admin:** `POST /tenants` stays decoupled from Identity (returns `{ id }` only). After creating a tenant, the platform operator (`SuperAdmin` / `TenantsManager`) creates a scoped `PrincipalType.User` principal via `POST /identity/principals` (with non-null tenant `principalScope`), attaches the `TenantAdminAccess` managed policy via `POST /identity/principals/{PrincipalId}/policies/managed/{ManagedPolicyId}`, and hands the credentials to the tenant manager.
- That `TenantAdmin` principal logs in via `POST /identity/auth/login-principal` and acts strictly within its policies and `PrincipalScope`.
- **Production platform operator:** Because `SuperAdmin` is currently seeded only when `IsDevelopment()`, production MUST bootstrap at least one non-managed `PrincipalType.User` platform operator (env/config-driven credentials, never hardcoded) so tenant creation and initial `TenantAdmin` provisioning are reachable outside dev.
- **No `initialAdminEmail` / Keycloak invite coupling** is added to `POST /tenants` for MVP.

### D1.2 — Two-track identity model & staff provisioning boundary (Option A)
- **Students & families (Keycloak track):** Keycloak owns `GlobalUser` identities (not bound to any tenant). Joining an Academy exchanges the external JWT via `POST /identity/auth/exchange-tenant-token`, creating a tenant-scoped `TenantUser` record managed by the API. Managed `PrincipalType.Role` principals (`PrincipalScope == null`) are attached to `TenantUser` via internal `TenantUserPrincipalAssignment` writers (enrollment / redemption consumers).
- **Admins, content creators, support, and library staff (IAM Principal track):** Provisioned as local `PrincipalType.User` principals (non-null `PrincipalScope`) via `POST /identity/principals` + policy attachment (`AttachManagedPolicy` / `AttachInlinePolicy`). They authenticate via `POST /identity/auth/login-principal` and use planned `POST /identity/users/{userId}/reset-password` for support password resets.
- **No `TenantUser` role-assignment HTTP endpoints in MVP** (`AssignPrincipalToUser` / `RemovePrincipalFromUser` stay internal-only). `identity:AssignRoles` in `docs/Permissions.md` is deferred/unused in MVP.

### D1.3 — `POST /identity/auth/register-student`: **Removed from MVP (Option A)**
- `POST /identity/auth/register-student` is obsolete and removed from the MVP surface (it creates a managed principal that cannot log in, and contradicts D1.2). All student onboarding uses Keycloak + `POST /identity/auth/exchange-tenant-token`.

### D1.4 — Platform vs tenant-assignable policies, strong typing, IDOR guard & `IPermissionEvaluator` (Option A+)
- **Cross-tenant IDOR fix:** Every principal-by-id endpoint (`GetPrincipalPolicies`, `AttachInlinePolicy`, `DetachInlinePolicy`, `AttachManagedPolicy`, `DetachManagedPolicy`, alongside `GetPrincipalById` / `DeletePrincipal`) MUST enforce tenant ownership (`principal.TenantId == callerTenantId`) and protect global principals from non-platform mutation; cross-tenant access returns `404 Principal.NotFound`.
- **Platform vs Tenant-Assignable policy separation:** Managed policies are explicitly classified as `Platform` (`SuperAdminAccess`, `TenantsManagerAccess`, `PlatformFinanceAccess`, `AppSupportAccess`) vs `TenantAssignable` (`TenantAdminAccess`, `TenantCourseManagerAccess`, `TeacherAccess`, `CourseWorkerAccess`, `TenantSupportAccess`, `Library*`, `StudentAccess`). Tenant-scoped callers receive `403` when attempting to attach a `Platform` policy.
- **Strongly-typed permissions:** Permissions are represented as strongly-typed definitions (with Platform vs Tenant scope metadata) rather than ad-hoc raw strings.
- **Extensible `IPermissionEvaluator` domain-service seam:** Optional per-permission evaluators may be registered and looked up dynamically before creating a principal or assigning a permission/policy (no requirement to register one for every permission).
  - The evaluator for `identity:ManagePrincipals` MUST verify that the target `PrincipalScope` does not exceed the creator's own `PrincipalScope` (rejecting `az:*`, `global`, or cross-tenant scopes from tenant-scoped callers with `403`).
  - `AttachInlinePolicy` / `AttachManagedPolicy` enforce the same scope/classification rules (`403` on platform policies or resources exceeding caller authority).

### D1.5 — Tenants `{Id}` route context & `tenants:List` split (Option A)
- `GET/PUT/PATCH/DELETE /tenants/{Id}` authorize against `ResourceArn.ForTenant(routeId)` without requiring a caller `tid` claim / `X-TenantId` header (platform actors pass via `az:*` / `AppUrn`; tenant callers pass only for their own `Id` and receive `403` for any other academy).
- Introduce platform-only permission **`tenants:List`** (on `ResourceArn.AppUrn`) for `GET /tenants`, granted only to `SuperAdminAccess`, `TenantsManagerAccess`, and `AppSupportAccess`. Tenant roles (`TenantAdminAccess`, `TenantSupportAccess`) keep `tenants:View` for their own `GET /tenants/{Id}` only.

### D1.6 — Production `PlatformFinanceAccess` policy & Payments maker permissions (Option A)
- Seed a `Platform`-classified managed policy **`PlatformFinanceAccess`** granting `payments:IssueRefund`, `payments:OpenReview`, `payments:ApproveReview`, `payments:RecordSettlement`, `payments:AdjustLedger`, `payments:RunReconciliation`, and `payments:ViewPlatformAnalytics` (assigned to distinct maker/checker `PrincipalType.User` principals in production; handler maker/checker checks remain mandatory). `payments:ManageProviders` and `payments:ManageAcademySettings` stay on platform-owner policies (`SuperAdminAccess` / `TenantsManagerAccess`).
- Grant `payments:ViewAnalytics` to `TenantAdminAccess` (per D0.12).
- Align maker permissions with Slice 5 spec:
  - `POST /payments/settlements/review-cases`: change `payments:OpenReview` → **`payments:RecordSettlement`**.
  - `POST /payments/review-cases` (`Type == "ManualCorrection"`): allow **`payments:OpenReview` OR `payments:AdjustLedger`**.

### D1.7 — Tenant lifecycle enforcement (`Suspended` / `Deactivated`): **Option A**
- `POST /identity/auth/exchange-tenant-token` and `POST /identity/auth/login-principal` require the target tenant to exist and be `Active` (`404 Tenant.NotFound` for unknown/deactivated, `403 Tenant.Suspended` for suspended).
- A cached tenant-status guard on tenant-plane API requests rejects `Suspended` (`403 Tenant.Suspended`) and `Deactivated` (`404 Tenant.NotFound`). Platform-plane routes (`/tenants/{Id}`, `AppUrn` operations) remain accessible so operators can inspect/reactivate.
- Deactivated/soft-deleted tenants return `404 Tenant.NotFound` on `PUT/PATCH/DELETE /tenants/{Id}` (removing unreachable `409 Tenant.Deactivated` / `Tenant.AlreadyDeactivated` from `docs/TenantsEndpoints.md`).
- Shorten or invalidate `GET /tenants/lookup` CDN cache on lifecycle events.

### D2.1 — Canonical ARN grammar & outside-tenant sentinel
> **Amended by ADR-0022 (2026-12-31):** Every `ResourcePath` is prefixed with its plural owning module key (`courses/...`, `videos/...`, `documents/...`, `assessments/...`, `libraries/...`, `identity/...`, `tenants/...`, `platform/root`) so `arn.ResourcePath.Split('/')[0]` directly routes contextual authorization and event handlers.

- **Outside-tenant / platform sentinel:** **`global`** is the sole outside-tenant `{tenantId}` sentinel. `ResourceArn.GlobalTenantGuid` (`Guid.Empty`) is removed, and `ResourceArn.Create` rejects `Guid.Empty`.
- **Platform root:** **`az:platform:global:root`** (retiring `az:app:global:app`).
- **Tenant root:** `ForTenant(tid)` → **`az:tenant:{tid}:tenant/{tid}`** (preserves `ExtractResourceId()` and puts `{tid}` in the `{tenantId}` segment so tenant-scoped principals cannot cross tenants or hit `global`). Platform tenant collection root → `az:tenant:global:root`.
- **Cross-tenant user:** `ForUser(uid)` → `az:user:global:user/{uid}`.
- **Service collection roots:** `ForServiceRoot(service, tid)` → **`az:{service}:{tid}:root`** (and `az:{service}:global:root` for platform collections). Fixes `GET /courses` wildcard bug.
- **Strict 4-segment `ResourcePattern`:** All patterns require all 4 segments (`ResourcePattern.All` → **`az:*:*:*`**) so omitted segments (e.g., `az:course`) cannot bypass tenant scoping. Fix `ResourceArn.Create(service, tenantId, path)` validation and fix `{placeholder}/*` expansion inside `ResourcePattern.IsMatch`.
- **Exact entity service names (Option B):** Nested resources retain distinct service names (`section`, `lesson`, `coursevideo`, `submission`, etc.) for readability and explicit object-type identification in ARNs. Subtree scopes that span child entity types use `az:*:{tid}:course/{courseId}/*` (or explicit service segments) — `IsMatch` still honors non-`*` `pService` so `az:course:{tid}:*` cannot accidentally match unrelated services like `library`.
- Dev databases/seeds are reset cleanly to match the new ARN grammar.

### D2.2 — Baseline student permissions & leaf-endpoint authorization (Option A+)
- **On `POST /identity/auth/exchange-tenant-token`:** Idempotently assign baseline `StudentAccess` at `ForTenant(tid)` (`az:tenant:{tid}:tenant/{tid}`) granting self-service student actions only (`courses:Enroll`, `assessments:Submit`, `enrollments:List`, etc.; NOT blanket `courses:View` on unpublished courses and NOT debug `video:List`/`video:View`).
- **Self-owned leaf routes use authenticated identity + ownership checks (matching Payments' pattern):**
  - `GET /courses/dashboard/{StudentId}`: require `token.UserId == StudentId` (`403` otherwise; ADR-0001 cross-tenant read preserved).
  - `GET /courses/enrollments`: students read only their own enrollments; staff use `enrollments:List` on `ForTenant(tid)`.
  - `GET /courses/enrollments/{Id}` & `POST /courses/enrollments/{EnrollmentId}/complete`: resolve parent `CourseId` from enrollment; authorize student ownership (`enrollment.StudentId == caller.UserId`) OR staff permission on `ForCourse(tid, courseId)`.
  - `POST /assessments/submissions/{SubmissionId}/submit` (and submission reads): because `ForAssessmentSubmission` (`az:submission:{tid}:submission/{id}`) does not sit under `course/{courseId}`, the policy adds a statement on `az:submission:{tid}:root` / `az:submission:{tid}:submission/*` AND the handler enforces ownership (`submission.StudentId == caller.UserId`).
- Each enrollment references `(CourseId, CoursePlanId)`, where each plan points to its IAM `Principal` (per ADR-0002/0003/0006/0007).
- `GET /courses` uses `ResourceArn.ForServiceRoot("course", tid)` (`az:course:{tid}:root`).
- Integration tests must include real-IAM (`Testing:BypassIAM=false`) coverage for both a `TenantUser` student and a `TenantAdmin` principal.

### D2.3 — Plan creation & video `playback-ticket` enforcement (Option B + direct DB check)
> **Amended by ADR-0020 & ADR-0021 (2026-12-30):** The student playback-ticket route moves to `POST /learn/courses/{courseId}/resources/{resourceId}/playback-ticket` (plus anonymous `.../preview/playback-ticket`), `VideoStreamAuthorization` validates `TenantId`/`UserId`/`VideoId`/`Fingerprint` (dropping `CourseId`/`ItemId` and caller-supplied `ForCourseVideo`), `cf_video_token` default TTL drops from 4h to 15 min, and `AccessTicketValid` / `X-Access-Ticket` is dormant/obsolete for online access (superseded by `TenantUserPrincipalAssignment.ExpiresAt`).

- **`AddPlan` stays minimal (Option B):** Keep ADR-0007 (validates `PrincipalId` exists and is not soft-deleted; does not auto-provision or hard-code course-only policies, because plans can govern multiple resource types). Remove non-existent `courses:Read` from `docs/specs/enrollment-lifecycle-and-access-tickets.md`.
- **`playback-ticket` uses a direct DB enrollment check, NOT `X-Access-Ticket`:** Because a 2h course-wide stateless `X-Access-Ticket` would let a canceled/refunded user script-mint fresh single-video CDN cookies (`cf_video_token`) for every video in the course, `POST /courses/{CourseId}/sections/{SectionId}/items/{ItemId}/playback-ticket` performs one indexed DB lookup on `(TenantId, UserId, CourseId)` to confirm `Active` + non-expired enrollment for students (staff with `courses:Edit`/`Approve` may preview without enrollment), and validates route `SectionId`/`ItemId` match `ResourceId`.
- **`X-Access-Ticket` scope:** Reserved for stateless cross-module checks with a short TTL (5–15 min) if needed later; existing `POST /courses/{CourseId}/access-tickets` remains documented with this security boundary.

### D2.4 — Assessments read endpoints: **Staff-only; no anonymous reads or answer-key leaks (Option B)**
- Remove `AllowAnonymous()` from `GET /assessments` and `GET /assessments/{Id}`.
- Both are **staff-only** (`assessments:View` / `assessments:Edit` on `ForServiceRoot("assessment", tid)` and `ForAssessment(tid, id)` respectively); `GET /assessments` supports an optional `status` filter.
- Students never call `GET /assessments/{Id}` — they receive student-safe quiz content (with `correctChoiceId`, `rubric`, `aiHint` stripped) exclusively from `POST /assessments/{assessmentId}/submissions` (contract locked in Round 3).

### D2.5 — VideoUploading security lockdown (Option A)
- Remove `video:List` and `video:View` from `StudentAccess`. Video list/get/state/edit/delete endpoints stay mapped as staff operational routes (with `TenantAdminAccess` receiving read-only `video:List` and `video:View`).
- Fix `DELETE /api/video-uploading/debug/videos/{id}` to authorize `ResourceArn.ForVideo(tenantId, id)` (never `Guid.Empty`), verify `video.TenantId == tenantId`, and emit a deletion integration event for S3/R2 and linked `CourseAsset` cleanup.
- `GET /api/video/{videoId}` requires `video:Stream` or a valid playback ticket, and returns the video's actual `Metadata.EncryptionMethod` (`licenseUrl: null` when `None`).
- SignalR `/hubs/video-progress` requires authentication and verifies tenant ownership + `video:View` inside `JoinVideoGroup(videoId)`.

### D2.6 — Documents scoping, public delivery & download contract (Option A)
> **Amended by ADR-0020 (2026-12-30):** `GET /documents/{DocumentId}/download-url` is strictly staff (`documents:View`) + public (`Document.IsPublic == true`) only — course enrollments are decoupled from Documents and `CheckActiveDocumentEnrollmentRequest` is deleted. Enrolled learners download course documents via Courses' composed `GET /learn/courses/{courseId}/resources/{resourceId}` endpoint (`10 min` signed URL from `OutputPrivate` / public CDN).

- `GET /documents/{DocumentId}/download-url`:
  - Allows **anonymous** access when `doc.IsPublic == true` (returns public CDN URL; tenant optional/resolved from document).
  - For private documents (`doc.IsPublic == false`), requires either **staff** (`documents:View`) **OR** an **active enrollment** in a course referencing that document (no tenant-wide student access to other courses' PDFs). _(Update #152: redundant `content:read` fallback was collapsed into `documents:View` because every seeded policy granting `content:read` already grants `documents:View` or `documents:*`.)_
  - Supports `variant=original` (defaulting to source S3 key when omitted or no processed variant exists) and derives filename extension + `Content-Type` from `doc.FileType` (never hardcodes `.webp`). Route path `/documents/{DocumentId}/download-url` is unchanged.
- `GET /api/documents` is **staff-only** (remove `documents:View` from `StudentAccess`) and adds `status`, `isPublic`, `type`, and `publicUrl?` to `DocumentSummaryResponse` (and `publicUrl?` to `DocumentDetailsResponse`).

## Consequences

- `POST /identity/principals`, `AttachManagedPolicy`, and `POST /identity/auth/login-principal` are part of the critical production onboarding path and MUST enforce strict scope/policy escalation guards (see D1.4).
- Password reset for a `TenantAdmin` (and any staff `PrincipalType.User`) uses the planned `POST /identity/users/{userId}/reset-password` endpoint (P1).
