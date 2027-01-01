# Assessments Module — HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Assessments/Presentation`.
The module exposes **12 HTTP endpoints**, all FastEndpoints classes discovered by `MapModulesEndpoint` (`AlphaZero.API/Program.cs`), which scans the module's Presentation assembly for `IEndpoint` implementations. There are no SignalR hubs, minimal APIs, or other HTTP surfaces in this module.

Module registration (`AssessmentsModule.cs`):
- Global: registers Assessments DbContext (schema `Assessments`) and singleton `IAssessmentsModule`.
- Private: repositories, query service, MediatR with `ValidationBehavior` and `UnitOfWorkDecoratorCommandHandler`, FluentValidation validators, grading services, and assessment content validators.
- Bus: EF outbox + module consumers on `Assessments` context (non-HTTP).

## Quick reference

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/assessments` | Permission `assessments:Create` on tenant ARN | Create an MCQ assessment (`Draft`) with optional initial content |
| GET | `/assessments` | Permission `assessments:View` on `az:assessment:{tid}:root` | List assessments in the current tenant (staff-only, paginated, optional `status` filter) |
| GET | `/assessments/{Id}` | Permission `assessments:View` on `az:assessment:{tid}:assessment/{Id}` | Get an assessment, optionally a specific content version (staff-only) |
| PUT | `/assessments/{AssessmentId}` | Permission `assessments:Edit` on `az:assessment:{tid}:assessment/{AssessmentId}` | Update assessment metadata (`title`, `description`, `passingScore`) |
| PUT | `/assessments/{AssessmentId}/content` | Permission `assessments:Edit` on `az:assessment:{tid}:assessment/{AssessmentId}` | Add a new content version snapshot |
| PATCH | `/assessments/{AssessmentId}/publish` | Permission `assessments:Publish` on `az:assessment:{tid}:assessment/{AssessmentId}` | Publish a `Draft` assessment (`Teacher`/`TenantCourseManager` only) |
| PATCH | `/assessments/{AssessmentId}/archive` | Permission `assessments:Archive` on `az:assessment:{tid}:assessment/{AssessmentId}` | Archive a `Draft` or `Published` assessment (`Teacher`/`TenantCourseManager` only) |
| POST | `/learn/courses/{CourseId}/resources/{ResourceId}/submissions` | Permission `assessments:Submit` on `az:submission:{tid}:root` + `TenantUser` + Courses placement auth | Start or idempotently resume a placement-scoped MCQ submission (answer keys stripped, `PassingScoreSnapshot` frozen) |
| GET | `/assessments/submissions` | Permission `assessments:ViewSubmissions` on assessment or tenant ARN | List non-in-progress submissions (staff, paginated, validated filters) |
| GET | `/assessments/submissions/me` | Authenticated `TenantUser` (tenant-scoped) | List the authenticated student's own submissions (paginated, includes `InProgress`) |
| GET | `/assessments/submissions/{SubmissionId}` | Owner `TenantUser` OR staff `assessments:ViewSubmissions` on parent assessment | Get submission detail (`correctChoiceId` revealed only when `Graded`) |
| POST | `/assessments/submissions/{SubmissionId}/submit` | Owner `TenantUser` + permission `assessments:Submit` on submission ARN | Submit answers, auto-grade MCQ, emit `AssessmentGradingCompletedIntegrationEvent` |

## Cross-cutting behavior

- **Routing / prefixes:** No global route prefix or API version prefix is configured in `Program.cs`; routes are exactly as listed.
- **Authorization implementation:** Protected endpoints use `AccessControl(action, request, tenantId => ResourceArn...)` metadata, enforced by the global `IAMPreprocessor` before the handler.
  - Missing/invalid authentication, missing tenant context (`Auth.TenantMissing`), or failed permission evaluation returns **403 Forbidden** via `SendForbiddenAsync`. The endpoint summaries/docs mention `401` for unauthenticated requests, but the actual preprocessor returns 403. `401` is only reachable if IAM is bypassed (`Testing:BypassIAM=true`) and a handler returns `Tenant.NotFound`.
  - When `Testing:BypassIAM=true` (configuration), `IAMDevPreprocessor` skips permission evaluation entirely.
- **No anonymous endpoints (ADR-0017 D2.4):** `GET /assessments` and `GET /assessments/{Id}` are staff-only (`assessments:View`). Students never call `GET /assessments/{Id}`.
- **Contextual authorization (ADR-0022):** Course-scoped principals may supply optional `targetResourceArn` on `POST /assessments` and header `X-Context-Resource-Arn` on single-resource authoring endpoints (`GET /assessments/{Id}`, `PUT /assessments/{AssessmentId}`, `PUT /assessments/{AssessmentId}/content`, `PATCH /assessments/{AssessmentId}/publish`, `PATCH /assessments/{AssessmentId}/archive`, and `GET /assessments/submissions` when `assessmentId` is provided). Fallback runs only after an **implicit** deny (never after explicit `Deny`), rejects cross-tenant ARNs with `403`, and returns `409 Resource.SharedAcrossContainers` on mutating calls (`PUT`/`PATCH`) when the assessment is active in more than one course. Flat `GET /assessments` and unfiltered `GET /assessments/submissions` stay tenant-wide only.
- **Tenant resolution:** `HttpTenantProvider` uses the `tid` JWT claim first, then the `X-TenantId` header. Data access has global tenant/soft-delete filters; with no resolvable tenant, reads return empty/404.
- **Error body shape:** Errors returned by handlers via `SendErrorResponseAsync` use the unified body:
  ```json
  { "status": 409, "title": "Assessment.Status",
    "errors": [{ "code": "Assessment.Status", "description": "...", "type": "Conflict", "metadata": null }] }
  ```
  Multiple errors map to 400. FastEndpoints request binding errors use `ProblemDetails` (`c.Errors.UseProblemDetails()`).
- **Paged responses:** `PagedResult<T>` serializes `items`, `totalCount`, `currentPage`, `pageSize`, plus computed `totalPages`, `hasNextPage`, `hasPreviousPage`.
- **Feature flags:** None in this module. The only conditional behavior is the global `Testing:BypassIAM` switch described above.

---

## Assessments

### 1. Create assessment

- **Endpoint:** `POST /assessments`
- **Class / file:** `CreateAssessmentEndpoint` — `Presentation/Endpoints/Assessments/Create/CreateAssessment.cs`
- **Purpose:** Creates a new MCQ assessment in `Draft` status with metadata and, optionally, an initial content version. Returns the new ID.
- **Auth:** Permission `assessments:Create` on `ResourceArn.ForTenant(tenantId)` (`az:tenant:{tenantId}:tenants/tenant/{tenantId}`). Uses tenant resolved from request context. Supports optional `targetResourceArn` for contextual authorization.
- **Request body:** `CreateAssessmentRequest`
  | Field | Type | Notes / validation |
  |---|---|---|
  | `title` | `string` | Required, non-empty, max 256 (`CreateAssessmentCommandValidator`); domain also rejects blank (`Assessment.Title`). |
  | `description` | `string?` | Optional (DB max 1024). |
  | `type` | `string` | Required, case-insensitive enum name: `MCQ`, `Handwritten`, `Hybrid`. Only `MCQ` is supported in MVP (D0.9). |
  | `passingScore` | `decimal` | Required; `>= 0`. |
  | `initialContent` | `AssessmentContent?` | Optional. `{ version: string = "1.0", items: AssessmentItem[] }`; content validation errors are propagated. |
  | `targetResourceArn` | `string?` | Optional container ARN (e.g., `az:course:{tenantId}:courses/course/{courseId}`) for contextual `assessments:Create` authorization and automatic pool registration via `AssessmentCreatedIntegrationEvent` (ADR-0022). |
- **Response:** `201 Created`, body `{ "id": "guid" }` (`CreateAssessmentResponse(Guid Id)`), `Location: /assessments/{id}`.
- **Notable errors:**
  - `400` — validation: title empty/too long, negative passing score, invalid type; `Assessment.UnsupportedType` for `Handwritten`/`Hybrid` (D0.9); `Assessment.Content` when `initialContent` contains non-MCQ questions.
  - `403` — unauthenticated, missing tenant context, or missing `assessments:Create`.
  - `401` — only if IAM bypassed and `Tenant.NotFound` returned by handler.
- **Notes:** LaTeX/math formatting stays opaque client-rendered `renderData` (D0.9).

### 2. Get assessment

- **Endpoint:** `GET /assessments/{Id}`
- **Class / file:** `GetAssessmentEndpoint` — `Presentation/Endpoints/Assessments/Get/GetAssessmentEndpoint.cs`
- **Purpose:** Returns assessment metadata plus its current content snapshot, or a specific content version when `version` is supplied. Staff-only (D2.4).
- **Auth:** Permission `assessments:View` on `ResourceArn.ForAssessment(tenantId, id)` (`az:assessment:{tenantId}:assessments/assessment/{id}`). Supports `X-Context-Resource-Arn`.
- **Request inputs:** `GetAssessmentRequest`
  | Location | Field | Type | Notes |
  |---|---|---|---|
  | Route | `id` | `Guid` | Assessment ID. |
  | Query | `version` | `int?` | Optional 1-based content version number. |
- **Response:** `200 OK`, `AssessmentDetailsDto`: `id (Guid)`, `title (string)`, `description (string?)`, `type (string: MCQ|Handwritten|Hybrid)`, `passingScore (decimal)`, `status (string: Draft|Published|Archived)`, `versionNumber (int)`, `content (AssessmentContent?)`.
- **Notable errors:**
  - `403` — unauthenticated, missing tenant context, or missing `assessments:View` (Students are rejected).
  - `404` — `Assessment.NotFound`; `Assessment.VersionNotFound` when a requested version does not exist.
  - `400` — binding error for malformed `id`/`version` (ProblemDetails).
- **Notes:** `versionNumber` is `0` and `content` is `null` when no current version/content exists. Version not found is represented internally with `-1` but converted to `404`.

### 3. List assessments

- **Endpoint:** `GET /assessments`
- **Class / file:** `ListAssessmentsEndpoint` — `Presentation/Endpoints/Assessments/List/ListAssessmentsEndpoint.cs`
- **Purpose:** Returns a paginated list of assessments for the resolved tenant, ordered by title, optionally filtered by status. Staff-only (D2.4).
- **Auth:** Permission `assessments:View` on `ResourceArn.ForServiceRoot("assessment", tenantId)` (`az:assessment:{tenantId}:root`).
- **Request inputs (query):** `ListAssessmentsRequest`
  | Field | Type | Default | Notes |
  |---|---|---|---|
  | `status` | `string?` | `null` | Optional case-insensitive `AssessmentStatus`: `Draft`, `Published`, `Archived`. Invalid values return `400`. |
  | `page` | `int` | `1` | Must be `>= 1`. |
  | `perPage` | `int` | `10` | Must be in `1..100`. |
- **Response:** `200 OK`, `PagedResult<AssessmentDto>` where each item is `id (Guid)`, `title (string)`, `description (string?)`, `type (string)`, `passingScore (decimal)`, `status (string)`.
- **Notable errors:**
  - `400` — invalid `page`, `perPage`, or `status`.
  - `403` — unauthenticated, missing tenant context, or missing `assessments:View` (Students are rejected).
- **Notes:** Sorting is `OrderBy(a => a.Title)`.

### 4. Update assessment metadata

- **Endpoint:** `PUT /assessments/{AssessmentId}`
- **Class / file:** `UpdateAssessmentEndpoint` — `Presentation/Endpoints/Assessments/Update/UpdateAssessmentEndpoint.cs`
- **Purpose:** Updates title, description, and passing score of a non-archived assessment.
- **Auth:** Permission `assessments:Edit` on `ResourceArn.ForAssessment(tenantId, assessmentId)`.
- **Request inputs:** `UpdateAssessmentRequest`
  | Location | Field | Type | Notes |
  |---|---|---|---|
  | Route | `assessmentId` | `Guid` | Required, non-empty. |
  | Body | `title` | `string` | Required, non-empty, max 256. |
  | Body | `description` | `string?` | Optional, max 1024. |
  | Body | `passingScore` | `decimal` | Required, `>= 0`. |
- **Response:** `204 No Content`.
- **Notable errors:**
  - `400` — validation failure.
  - `403` — missing `assessments:Edit`.
  - `404` — `Assessment.NotFound`.
  - `409` — `Assessment.Status` if `Archived`.

### 5. Update assessment content

- **Endpoint:** `PUT /assessments/{AssessmentId}/content`
- **Class / file:** `UpdateAssessmentContentEndpoint` — `Presentation/Endpoints/Assessments/UpdateContent/UpdateAssessmentContent.cs`
- **Purpose:** Appends a new immutable content version snapshot to an existing MCQ assessment and makes it current.
- **Auth:** Permission `assessments:Edit` on `ResourceArn.ForAssessment(tenantId, assessmentId)` (`az:assessment:{tenantId}:assessments/assessment/{assessmentId}`). Supports `X-Context-Resource-Arn` (`409 Resource.SharedAcrossContainers` when shared).
- **Request inputs:** `UpdateAssessmentContentRequest`
  | Location | Field | Type | Notes |
  |---|---|---|---|
  | Route | `assessmentId` | `Guid` | Required, non-empty (`UpdateAssessmentContentCommandValidator`). |
  | Body | `content` | `AssessmentContent` | Required, non-null. Shape: `{ version: string = "1.0", items: AssessmentItem[] }`. |

  `AssessmentItem`: `{ id: string, type: "Paragraph"|"Question" (enum), renderData: object (ignored by backend), questionType?: "MCQ"|"Handwritten"|"Voice"|"Video", points?: decimal, gradingData?: { choices?: [{ id, renderData }], correctChoiceId?: string, shuffleOptions: bool, rubric?: string, aiHint?: string } }`.
- **Response:** `204 No Content` (no body). Increments version number sequentially (`1, 2, 3...`) — `AssessmentRepository.GetByIdAsync` includes `Versions` — and sets it as `CurrentVersionId`.
- **Notable errors:**
  - `400` — validation (`AssessmentId` empty, `Content` null); `Assessment.UnsupportedType` for `Handwritten`/`Hybrid` assessments (D0.9); `Assessment.Content` when a question type doesn't match `MCQ`.
  - `403` — unauthenticated, missing/invalid tenant, or missing `assessments:Edit`.
  - `404` — `Assessment.NotFound`.
  - `409` — `Assessment.Status` ("Cannot update content of an archived assessment.").

### 6. Publish assessment

- **Endpoint:** `PATCH /assessments/{AssessmentId}/publish`
- **Class / file:** `PublishAssessmentEndpoint` — `Presentation/Endpoints/Assessments/Publish/PublishAssessmentEndpoint.cs`
- **Purpose:** Transitions an assessment from `Draft` to `Published` (D0.10). No `UnderReview`/`Approved` sub-workflow in MVP.
- **Auth:** Permission `assessments:Publish` on `ResourceArn.ForAssessment(tenantId, assessmentId)` (`Teacher` and `TenantCourseManager` only; excluded from `CourseWorker`).
- **Response:** `204 No Content`.
- **Notable errors:**
  - `400` — `Assessment.NoContent` if no content version or no question items exist.
  - `403` — missing `assessments:Publish` (`CourseWorker` gets `403`).
  - `404` — `Assessment.NotFound`.
  - `409` — `Assessment.Status` if not currently `Draft` (`Published` or `Archived`).

### 7. Archive assessment

- **Endpoint:** `PATCH /assessments/{AssessmentId}/archive`
- **Class / file:** `ArchiveAssessmentEndpoint` — `Presentation/Endpoints/Assessments/Archive/ArchiveAssessmentEndpoint.cs`
- **Purpose:** Transitions an assessment from `Draft` or `Published` to `Archived` (D0.10).
- **Auth:** Permission `assessments:Archive` on `ResourceArn.ForAssessment(tenantId, assessmentId)` (`Teacher` and `TenantCourseManager` only; excluded from `CourseWorker`).
- **Response:** `204 No Content`.
- **Notable errors:**
  - `403` — missing `assessments:Archive` (`CourseWorker` gets `403`).
  - `404` — `Assessment.NotFound`.
  - `409` — `Assessment.Status` if already `Archived`.

---

## Submissions

### 8. Start or resume submission *(replaces retired `POST /assessments/{AssessmentId}/submissions`)*

- **Endpoint:** `POST /learn/courses/{CourseId:guid}/resources/{ResourceId:guid}/submissions`
- **Retired legacy route:** `POST /assessments/{AssessmentId}/submissions` is retired (ADR-0020); students must start attempts via the course placement route above.
- **Class / file:** `StartSubmissionEndpoint` — `Presentation/Endpoints/Submissions/Start/StartSubmissionEndpoint.cs`
- **Purpose:** Authorizes the course placement via Courses (`AuthorizeCourseResourceRequest`), starts a new `InProgress` MCQ submission pinned to the assessment's `CurrentVersionId` and snapshotted `PassingScore`, or idempotently resumes the existing `InProgress` submission for `(tenantId, studentId, courseId, curriculumResourceId)`. Retakes are allowed once no `InProgress` submission exists.
- **Auth:** Permission `assessments:Submit` on `ResourceArn.ForServiceRoot("submission", tenantId)` (`az:submission:{tenantId}:root`), authenticated `TenantUser`, plus Courses placement/enrollment verification.
- **Response:**
  - `201 Created` (new submission, `Location: /assessments/submissions/{submissionId}`, `Cache-Control: no-store`)
  - `200 OK` (existing `InProgress` submission resumed, `Cache-Control: no-store`)
  - Body: `{ submissionId, assessmentId, versionNumber, status: "InProgress", title, description?, content }` with `correctChoiceId`, `rubric`, and `aiHint` stripped from `content`.
- **Notable errors:**
  - `400` — validation failure.
  - `401` / `403` — unauthenticated, missing tenant, missing `assessments:Submit`, missing enrollment/permission, or non-`TenantUser` caller.
  - `404` — `Assessment.NotFound` (unpublished `Draft`/`Archived` assessments are masked as `404`).
  - `409` — `Assessment.NoContent` or `Assessment.NotPublished`.
  - `503` — course resource authorization unavailable (fail-closed).

### 9. List submissions (staff)

- **Endpoint:** `GET /assessments/submissions`
- **Class / file:** `ListSubmissionsEndpoint` — `Presentation/Endpoints/Submissions/List/ListSubmissionsEndpoint.cs`
- **Purpose:** Returns a paginated list of submissions (excluding `InProgress`) optionally filtered by assessment and/or status, ordered by `SubmittedAt` descending.
- **Auth:** Permission `assessments:ViewSubmissions`; resource ARN is `ResourceArn.ForAssessment(tenantId, assessmentId)` when `assessmentId` is provided, otherwise `ResourceArn.ForTenant(tenantId)`.
- **Request inputs (query):** `ListSubmissionsRequest`
  | Field | Type | Default | Notes |
  |---|---|---|---|
  | `assessmentId` | `Guid?` | `null` | Optional assessment filter; also changes the permission resource scope. |
  | `status` | `string?` | `null` | Case-insensitive `SubmissionStatus` name: `InProgress`, `Submitted`, `UnderReview`, `Graded`. Invalid values return `400`. `InProgress` is always excluded from this staff listing. |
  | `page` | `int` | `1` | Must be `>= 1` (`400` otherwise). |
  | `perPage` | `int` | `10` | Must be in `1..100` (`400` otherwise). |
- **Response:** `200 OK`, `PagedResult<SubmissionSummaryDto>` where each item is `id (Guid)`, `assessmentId (Guid)`, `studentId (Guid)`, `status (string)`, `totalScore (decimal?)`, `passed (bool?)`, `passingScore (decimal)`, `submittedAt (DateTime?)`.
- **Notable errors:**
  - `400` — invalid `page`, `perPage`, or `status`, or query binding error.
  - `403` — unauthenticated, missing tenant, or missing `assessments:ViewSubmissions` on the resolved ARN.
- **Notes:** Route literal `/assessments/submissions` shadows the parameterized `GET /assessments/{Id}` for that path.

### 10. List my submissions (student)

- **Endpoint:** `GET /assessments/submissions/me`
- **Class / file:** `GetMySubmissionsEndpoint` — `Presentation/Endpoints/Submissions/Me/GetMySubmissionsEndpoint.cs`
- **Purpose:** Returns a paginated history of the authenticated `TenantUser`'s own submissions in the current tenant (including `InProgress`). `StudentId` is always taken from the JWT token.
- **Auth:** Authenticated `TenantUser` (tenant-scoped). Staff `Principal` callers receive `403`.
- **Request inputs (query):** `GetMySubmissionsRequest`
  | Field | Type | Default | Notes |
  |---|---|---|---|
  | `assessmentId` | `Guid?` | `null` | Optional assessment filter. |
  | `status` | `string?` | `null` | Optional case-insensitive `SubmissionStatus` name. Invalid values return `400`. |
  | `page` | `int` | `1` | Must be `>= 1` (`400` otherwise). |
  | `perPage` | `int` | `10` | Must be in `1..100` (`400` otherwise). |
- **Response:** `200 OK`, `PagedResult<SubmissionSummaryDto>` (includes `passed?`, `passingScore`, `submittedAt?`).
- **Notable errors:**
  - `400` — invalid `page`, `perPage`, or `status`.
  - `401` / `403` — unauthenticated, missing tenant, or non-`TenantUser` caller.

### 11. Get submission detail

- **Endpoint:** `GET /assessments/submissions/{SubmissionId:guid}`
- **Class / file:** `GetSubmissionByIdEndpoint` — `Presentation/Endpoints/Submissions/GetById/GetSubmissionByIdEndpoint.cs`
- **Purpose:** Returns detailed submission state and per-question review items. `correctChoiceId` (along with `isCorrect` and `pointsAwarded`) is included **only** when `status == "Graded"`.
- **Auth:** Owner `TenantUser` (`submission.StudentId == caller.UserId`) OR staff with `assessments:ViewSubmissions` on `ResourceArn.ForAssessment(tenantId, submission.AssessmentId)`. Cross-student access returns `403`.
- **Response:** `200 OK`, `SubmissionDetailDto`: `{ id, assessmentId, studentId, versionNumber, status, totalScore?, passed?, passingScore, submittedAt?, items: [{ questionId, selectedChoiceId?, isCorrect?, pointsAwarded?, maxPoints, correctChoiceId? }] }`.
- **Notable errors:**
  - `401` / `403` — unauthenticated, missing tenant, cross-student, or missing `assessments:ViewSubmissions`.
  - `404` — `Submission.NotFound`.

### 12. Submit assessment

- **Endpoint:** `POST /assessments/submissions/{SubmissionId:guid}/submit`
- **Class / file:** `SubmitAssessmentEndpoint` — `Presentation/Endpoints/Submissions/Submit/SubmitAssessment.cs`
- **Purpose:** Submits the owning student's responses for an `InProgress` submission, runs automated MCQ grading, and emits `AssessmentGradingCompletedIntegrationEvent` (via EF outbox) with `EventId`, `TenantId`, `SubmissionId`, `AssessmentId`, `StudentId`, `Score`, and `IsSuccess`.
- **Auth:** Owner `TenantUser` (`submission.StudentId == caller.UserId`) + permission `assessments:Submit` on `ResourceArn.ForAssessmentSubmission(tenantId, submissionId)` (`az:submission:{tenantId}:assessments/submission/{submissionId}`). Cross-student calls return `403`.
- **Request inputs:** `SubmitAssessmentRequest`
  | Location | Field | Type | Notes |
  |---|---|---|---|
  | Route | `submissionId` | `Guid` | Route-only (`[RouteParam]`); body no longer accepts duplicate `submissionId`. |
  | Body | `responses` | `AssessmentSubmissionResponses` | Required, non-null `{ answers: Dictionary<string, object> }` with non-null `answers`. |
- **Response:** `200 OK`, `SubmitAssessmentResponse`: `{ score: decimal | null, passed: bool | null, status: "Graded" | "UnderReview" }`.
- **Notable errors:**
  - `400` — validation failure (missing/null `responses` or `answers`) or domain `Submission.Empty` when `answers` is empty.
  - `401` / `403` — unauthenticated, missing tenant, missing `assessments:Submit`, non-`TenantUser`, or cross-student (`Submission.Forbidden`).
  - `404` — `Submission.NotFound`; `Assessment.NotFound`.
  - `409` — `Submission.Status` ("Only in-progress submissions can be submitted.").
- **Notes:** Students start submissions via `POST /learn/courses/{CourseId}/resources/{ResourceId}/submissions`. `Submit` re-authorizes placement access via Courses before grading (denies mid-attempt suspension/expiry with `403`, leaving submission `InProgress`). `McqQuestionResolver` is the only registered `IQuestionResolver`; missing/unmatched answers score `0`.

---

## Deferred endpoints (MVP scope decision)

- **`POST /assessments/submissions/{id}/grade`** — **deferred.** MVP supports MCQ only, which is auto-graded by `POST /assessments/submissions/{SubmissionId}/submit`. There is no teacher manual-grading endpoint and no handwritten-answer review flow in the MVP; `UnderReview` submissions have no grading endpoint until manual question types are introduced.
