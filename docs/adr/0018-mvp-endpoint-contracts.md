# MVP endpoint contracts for missing P0/P1 routes and bug fixes

**Status:** accepted (2026-12-27)

## Context

ADRs 0016 and 0017 lock MVP scope cuts and IAM/ARN security boundaries. This ADR locks the exact route, auth/ARN, DTO, validation, status/error, state-transition, idempotency, and pagination contracts for the remaining P0/P1 endpoints identified in `/tmp/opencode/endpoint-journey/*.md`, so `docs/{Module}Endpoints.md` can be updated unambiguously before `/to-spec` and `/to-tickets`.

## Round 3 Decisions

### D3.1 — Assessments MVP endpoint contracts (Option A)
> **Amended by ADR-0020 (2026-12-30):** The flat student start route `POST /assessments/{assessmentId}/submissions` is superseded by `POST /learn/courses/{courseId}/resources/{resourceId}/submissions` (staff-gated or retired after migration). `AssessmentSubmission` adds non-nullable `CourseId`, `SectionId`, `CurriculumItemId`, `CurriculumResourceId`, and `PassingScoreSnapshot` (from `Assessment.PassingScore`); `InProgress` resume keys on `(TenantId, StudentId, CourseId, CurriculumResourceId)`. Flat submission-addressed lifecycle routes (`submit`, `get`, `me`) remain, with `submit` re-authorizing the stored placement via `AuthorizeCourseResourceRequest`.

- **`POST /assessments/{assessmentId}/submissions` (new):**
  - Auth: `assessments:Submit` on `ResourceArn.ForServiceRoot("submission", tid)` (`az:submission:{tid}:root`) + authenticated `TenantUser`.
  - Idempotency: if an `InProgress` submission already exists for `(tenantId, assessmentId, studentId)`, return it (`200 OK`); otherwise create `InProgress` pinned to `CurrentVersionId` (`201 Created`, `Location: /assessments/submissions/{submissionId}`). Retakes are allowed once no `InProgress` submission exists.
  - Response: `{ submissionId, assessmentId, versionNumber, status: "InProgress", title, description?, content }` with `correctChoiceId`, `rubric`, `aiHint` stripped.
  - Errors: `400`, `401`/`403`, `404 Assessment.NotFound` (unpublished masked as `404`), `409 Assessment.NoContent`.
- **`GET /assessments/submissions/{submissionId}` (new):**
  - Auth: owner `TenantUser` (`submission.StudentId == caller.UserId`, per D2.2) OR staff `assessments:ViewSubmissions` on `ForAssessment(tid, submission.AssessmentId)`.
  - Response: `{ id, assessmentId, studentId, versionNumber, status, totalScore?, passed?, passingScore, submittedAt?, items: [{ questionId, selectedChoiceId?, isCorrect?, pointsAwarded?, maxPoints, correctChoiceId? }] }` (`correctChoiceId` included only when `status == "Graded"`).
  - Errors: `401`/`403` (missing submissions are masked as `403 Forbidden` via `NotFoundPolicy.MaskAsForbidden` to prevent existence oracles).
- **`GET /assessments/submissions/me` (new):**
  - Auth: authenticated `TenantUser` (tenant-scoped; `StudentId` from token only).
  - Query: `assessmentId?`, `status?`, `page = 1`, `perPage = 10` (`1..100`).
  - Response: `PagedResult<SubmissionSummaryDto>` (including `passed?` and `passingScore`).
  - Errors: `400` paging/invalid `status`, `401`/`403`.
- **`PUT /assessments/{assessmentId}` (new):**
  - Auth: `assessments:Edit` on `ForAssessment(tid, assessmentId)`.
  - Body: `{ title (required, max 256), description? (max 1024), passingScore (>= 0) }`.
  - Response: `204 No Content`. Errors: `400`, `403`, `404 Assessment.NotFound`, `409 Assessment.Status` (if `Archived`).
- **`PATCH /assessments/{assessmentId}/publish` & `PATCH /assessments/{assessmentId}/archive` (new):**
  - Auth: `assessments:Publish` / `assessments:Archive` on `ForAssessment(tid, assessmentId)` (`Teacher` & `TenantCourseManager` only; excluded from `CourseWorker`).
  - Transitions: `publish` `Draft -> Published` (`400 Assessment.NoContent` if no content version/questions); `archive` `Draft|Published -> Archived`; invalid transitions return `409 Assessment.Status`.
  - Response: `204 No Content`. Errors: `403`, `404 Assessment.NotFound`, `409 Assessment.Status`.
- **Existing Assessments fixes:**
  - `POST /assessments` & `PUT /assessments/{AssessmentId}/content`: reject `Handwritten`/`Hybrid` with `400 Assessment.UnsupportedType`; propagate `UpdateContent` validation errors from `Create`; fix `AssessmentRepository.GetByIdAsync` to `Include(Versions)` so `versionNumber` increments properly.
  - `POST /assessments/submissions/{SubmissionId}/submit`: add FluentValidation requiring non-null `responses`/`answers`; drop duplicate body `submissionId` (use route param); return `200 { score, passed, status: "Graded" }`.
  - `GET /assessments` & `GET /assessments/{Id}`: staff-only per D2.4; add `status` filter to `GET /assessments`; enforce `page >= 1`, `perPage` in `1..100`, and `400` on invalid `status` on both `GET /assessments` and `GET /assessments/submissions`.

### D3.2 — Courses missing MVP endpoints, audit fixes & role grants (Option A)
- **`GET /courses/analytics/tenant` (new, per D0.12):**
  - Auth: `courses:ViewAnalytics` on `ResourceArn.ForServiceRoot("course", tid)` (`TenantAdminAccess`, `TenantCourseManagerAccess`).
  - Response (`200 OK`): `{ tenantId, totalCourses, publishedCourses, draftCourses, underReviewCourses, totalEnrollments, activeEnrollments, suspendedEnrollments, expiredEnrollments, inactiveEnrollments }`.
- **`GET /courses` enhancement (per D0.8 & D2.1):**
  - Auth: `courses:View` on `ResourceArn.ForServiceRoot("course", tid)` (replaces invalid `*` wildcard).
  - Query: add optional `status?: string` (`Draft | UnderReview | Approved | Published | Archived`, invalid → `400`).
  - Persist `RejectionReason` / `RejectedOn` on `Course.Reject(reason)` (cleared on next submit/approve/publish); expose on `CourseSummaryDto` and `GET /courses/{Id}`.
- **`GET /courses/enrollments/{Id}/audit` (new):**
  - Auth: staff-only `enrollments:View` resolved against parent `ForCourse(tid, enrollment.CourseId)`.
  - Query: `page = 1`, `perPage = 25` (`1..100`).
  - Response (`200 OK`): `PagedResult<EnrollmentAuditEntryDto>` `{ id, eventKind, actorId?, occurredOn, metadata }` (newest first). Errors: `400`, `401`/`403` (missing enrollments are masked as `403 Forbidden` via `NotFoundPolicy.MaskAsForbidden` to prevent existence oracles).
- **Enrollment mutation & permission fixes:**
  - Introduce least-privilege **`enrollments:Manage`** for `PATCH /courses/enrollments/{Id}/suspend`, `PATCH /courses/enrollments/{Id}/reactivate`, and `POST /courses/enrollments/{Id}/deactivate`, resolved against parent `ForCourse(tid, enrollment.CourseId)` (granted to `TenantAdminAccess`, `TenantCourseManagerAccess`, `CourseWorkerAccess`, `TenantSupportAccess`).
  - `DeactivateEnrollmentByIdCommandHandler` must record the caller's actor ID (not `null`).
- **Role alignment:**
  - `TenantSupportAccess` adds `subjects:Create`, `subjects:Edit`, `enrollments:Manage`, and bounded `identity:ManagePrincipals` (guarded by D1.4's `IPermissionEvaluator`).
  - `TeacherAccess` does **not** receive `video:Upload`/`documents:Upload` (CourseWorker & TenantCourseManager own uploads).

### D3.3 — Library RBAC fixes, hashed-only code search & missing MVP endpoints (Option A)
- **Hashed-only invariant:** Access codes are stored **hashed only**; plaintext is returned once at mint time and never stored, logged, or returned in any read/search DTO. Code lookup supports **exact hash-normalized `rawCode` match only** (never substring/prefix search on secrets).
- **Permission split (per D0.11):**
  - Introduce **`library:ManageInventory`** for `POST /library/access-codes/batches/{BatchId}/distribute`, `POST /library/access-codes/void`, and `POST /library/access-codes/batches/{BatchId}/void` (`LibraryManagerAccess` only).
  - `LibraryWorkerAccess`: **`library:SellCodes` only** (remove `library:GenerateCodes`).
  - `LibraryAccountantAccess`: **`library:Audit` + `library:AttachCourses` only** (remove `library:SellCodes`).
  - `POST /library/access-codes/sell`: after loading the code, re-evaluate `library:SellCodes` against `ForLibrary(tid, accessCode.LibraryId)` (or `ForTenant(tid)` only for unassigned admin codes `LibraryId == null`); mismatch → `403`.
- **`GET /library/access-codes/search` (new):**
  - Auth: `library:SellCodes` on `ForLibrary(tid, libraryId)` (required for library-scoped Workers; optional for tenant-scoped Managers).
  - Query: `libraryId?`, `rawCode?` (exact hash-normalized match), `batchId?`, `status?`, `page = 1`, `perPage = 25` (`1..100`).
  - Response (`200 OK`): `PagedResult<AccessCodeSummaryDto>` `{ id, batchId?, libraryId?, targetResourceArn, status, faceValue, currency, soldAt?, redeemedAt?, voidedAt? }`.
- **Tenant-wide `GET /library/audit-logs`:** keep `/library/libraries/{LibraryId}/audit-logs` library-scoped; allow optional `libraryId?` on `/library/audit-logs` (omitted → `library:Audit` on `ForTenant(tid)`), plus optional `action?` (`Generated | Distributed | Sold | Redeemed | Voided | Expired`), `from?`, `to?`, `page = 1`, `perPage = 50` (`1..100`).
- **Manager inventory reads (new):**
  - `GET /library/libraries/{LibraryId}/access-codes` (`library:Audit` on `ForLibrary(tid, LibraryId)`, optional `status`, `batchId`, `page`, `perPage` → `PagedResult<AccessCodeSummaryDto>`).
  - `GET /library/access-codes/batches/{BatchId}` (`library:Audit` on owning library or tenant → `{ batchId, libraryId, targetResourceArn, totalCodes, minted, distributed, sold, redeemed, voided, expired, createdAt }`).
- **Late POS sale on `Redeemed` code:** allow `POST /library/access-codes/sell` on a `Redeemed` code with no existing `SaleRecord` (records immutable `SaleRecord`, status remains `Redeemed`, clears `UnsoldRedemption` fraud flag). Duplicate sale remains `409 AccessCode.AlreadySold`.
- **Pagination fix:** `GET /library/libraries` validates `Page >= 1`, `PerPage` in `1..100`.

### D3.4 — Payments P1 discovery & operations endpoints (Option A — zero schema changes)
All platform ARNs use `az:platform:global:root` (per D2.1). No new DB tables or columns required.
- **`GET /payments/provider-accounts/directory` (new):** Auth = any of `payments:ManageProviders`, `ManageAcademySettings`, `ViewAnalytics`, `ViewPlatformAnalytics`, `OpenReview`, `RecordSettlement`, `AdjustLedger`. Returns `{ id, providerName, environment, status, routes: [{ id, integrationCurrency, settlementCurrency, presentmentMode, isEnabled }] }` (no secret names unless caller holds `ManageProviders`).
- **`GET /payments/ledger-accounts` (new):** Auth = `payments:RecordSettlement | AdjustLedger | OpenReview`. Query: `tenantId?`, `providerAccountId?`, `currency?`, `role?`, `page = 1`, `pageSize = 50` (`1..100`). Returns `PagedResult<LedgerAccountDto>`.
- **`GET /payments/refunds` (new):** Auth = `payments:IssueRefund`. Query: `tenantId?`, `purchaseId?`, `providerAccountId?`, `status?` (`Pending | Succeeded | Failed`), `page = 1`, `pageSize = 25` (`1..100`). Returns `PagedResult<RefundSummaryDto>`.
- **`GET /payments/webhooks` (new):** Auth = `payments:RunReconciliation`. Query: `providerName?`, `state?`, `fromUtc?`, `toUtc?`, `page = 1`, `pageSize = 25` (`1..100`). Metadata only from `WebhookEvents` (never loads `WebhookEventPayloads`). Returns `PagedResult<WebhookEventSummaryDto>`.
- **`GET /payments/settlements` (new):** Auth = `payments:RecordSettlement | ViewPlatformAnalytics`. Query: `tenantId?`, `providerAccountId?`, `currency?`, `page = 1`, `pageSize = 25` (`1..100`). Returns `PagedResult<SettlementDto>`.
- **`PATCH /payments/provider-accounts/{Id:guid}` (new):** Auth = `payments:ManageProviders`. Body: `{ externalAccountId?, credentialSecretName?, webhookSecretName? }` (at least one field required; secret names only, audited). `externalAccountId` is immutable (matching `ProviderConfiguration.cs`, the `TR_ProviderAccounts_Identity` DB trigger, and `docs/PaymentsEndpoints.md`); changing it returns `409 ProviderAccount.IdentityImmutable`, while supplying the existing value is treated as a no-op. Returns `200 OK ProviderAccountDto`. Errors: `400`, `403`, `404 ProviderAccount.NotFound`, `409 ProviderAccount.IdentityImmutable`.
- **Platform purchase lookup & doc note:** allow `payments:IssueRefund` on existing `GET /payments/analytics/transactions`; clarify in `docs/PaymentsEndpoints.md` that `Payments:EnabledProviders` syncs into DB `PaymentProviders.IsEnabled` on migration/startup.

### D3.5 — Identity P1 operational endpoints & fixes (Option A + BFF token refresh)
- **`POST /identity/users/{userId}/reset-password` (planned, per P1):**
  - Auth: `identity:ManagePrincipals` on `ForTenant(tid)` (platform actors via `az:*`, bounded by D1.4 `IPermissionEvaluator`).
  - Target: local non-managed `PrincipalType.User` only (`principal.TenantId == callerTenantId` for tenant callers; cross-tenant → `404 Principal.NotFound`).
  - Body: `{ newPassword: string (required, min 8) }`. Response: `204 No Content`. Audit actor + target ID + timestamp (never log password).
  - Errors: `400` validation, `403` permission/scope exceeded, `404 Principal.NotFound`, `409 Principal.ManagedOrRole` (`PrincipalType.Role` or `IsManaged == true`).
- **`GET /identity/principals` (new):**
  - Auth: `identity:ManagePrincipals` on `ForTenant(tid)`.
  - Query: `search?` (max 100), `principalType?` (`User | Role`), `includeDeleted = false`, `page = 1`, `perPage = 25` (`1..100`).
  - Response: `PagedResult<PrincipalDto>` `{ id, username, name, principalType, principalScopeUrn?, isDeleted }`.
- **`GET /identity/resources/{ResourceType}/{ResourceId}/principals`:** deferred/removed from MVP surface (repository is a stub returning `[]`).
- **Device & auth hardening:**
  - `POST /identity/auth/exchange-tenant-token`: allow non-GUID external IDP `sub` in `IAMPreprocessor` (no incidental `403 Auth.InvalidClaims`); reject empty/whitespace `publicKey` with `400` when registering a device.
  - `POST /identity/users/devices` & `POST /identity/users/devices/main`: require `auth_method == TenantUser` (`403` otherwise) and `Guid.TryParse` on `sub` (`401` on invalid GUID).
  - `GET /identity/users/devices` (new): returns caller's own registered devices (`TenantUser` auth).
  - `POST /identity/users/{tenantUserId}/devices/reset-main` (new): support recovery clearing the 90-day main-device cooldown (`identity:ManagePrincipals` on `ForTenant(tid)`, audited, `204 No Content`).
  - **Stale `main_device_id` claim after `SetMainDevice`:** handled by a BFF refresh/re-login action that clears the session and re-authenticates; no backend claim-read change required.
