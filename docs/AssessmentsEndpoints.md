# Assessments Module — HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Assessments/Presentation`.
The module exposes **6 HTTP endpoints**, all FastEndpoints classes discovered by `MapModulesEndpoint` (`AlphaZero.API/Program.cs`), which scans the module's Presentation assembly for `IEndpoint` implementations. There are no SignalR hubs, minimal APIs, or other HTTP surfaces in this module.

Module registration (`AssessmentsModule.cs`):
- Global: registers Assessments DbContext (schema `Assessments`) and singleton `IAssessmentsModule`.
- Private: repositories, query service, MediatR with `ValidationBehavior` and `UnitOfWorkDecoratorCommandHandler`, FluentValidation validators, grading services, and assessment content validators.
- Bus: EF outbox + module consumers on `Assessments` context (non-HTTP).

## Quick reference

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/assessments` | Permission `assessments:Create` on tenant ARN | Create an assessment (Draft) with optional initial content |
| GET | `/assessments` | Anonymous | List assessments in the current tenant (paginated) |
| GET | `/assessments/{Id}` | Anonymous | Get an assessment, optionally a specific content version |
| PUT | `/assessments/{AssessmentId}/content` | Permission `assessments:Edit` on assessment ARN | Add a new content version snapshot |
| GET | `/assessments/submissions` | Permission `assessments:ViewSubmissions` on assessment or tenant ARN | List non-in-progress submissions (paginated, filterable) |
| POST | `/assessments/submissions/{SubmissionId}/submit` | Permission `assessments:Submit` on submission ARN | Submit answers, grade automatically, or mark for manual review |

## Cross-cutting behavior

- **Routing / prefixes:** No global route prefix or API version prefix is configured in `Program.cs`; routes are exactly as listed.
- **Authorization implementation:** Protected endpoints use `AccessControl(action, request, tenantId => ResourceArn...)` metadata, enforced by the global `IAMPreprocessor` before the handler.
  - Missing/invalid authentication, missing tenant context (`Auth.TenantMissing`), or failed permission evaluation returns **403 Forbidden** via `SendForbiddenAsync`. The endpoint summaries/docs mention `401` for unauthenticated requests, but the actual preprocessor returns 403. `401` is only reachable if IAM is bypassed (`Testing:BypassIAM=true`) and a handler returns `Tenant.NotFound`.
  - When `Testing:BypassIAM=true` (configuration), `IAMDevPreprocessor` skips permission evaluation entirely.
- **Anonymous endpoints:** `GET /assessments` and `GET /assessments/{Id}` call `AllowAnonymous()` and carry no `AccessControl` metadata, so IAM does not challenge them.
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
- **Purpose:** Creates a new assessment in `Draft` status with metadata and, optionally, an initial content version. Returns the new ID.
- **Auth:** Permission `assessments:Create` on `ResourceArn.ForTenant(tenantId)` (`az:tenant:global:tenant/{tenantId}`). Uses tenant resolved from request context.
- **Request body:** `CreateAssessmentRequest`
  | Field | Type | Notes / validation |
  |---|---|---|
  | `title` | `string` | Required, non-empty, max 256 (`CreateAssessmentCommandValidator`); domain also rejects blank (`Assessment.Title`). |
  | `description` | `string?` | Optional (DB max 1024). |
  | `type` | `string` | Required, case-insensitive enum name: `MCQ`, `Handwritten`, `Hybrid`. |
  | `passingScore` | `decimal` | Required; `>= 0`. |
  | `initialContent` | `AssessmentContent?` | Optional. `{ version: string = "1.0", items: AssessmentItem[] }`; see content shape below. |
- **Response:** `201 Created`, body `{ "id": "guid" }` (`CreateAssessmentResponse(Guid Id)`), `Location: /assessments/{id}`.
- **Notable errors:**
  - `400` — validation: title empty/too long, negative passing score, invalid type; domain `Assessment.Title`, `Assessment.PassingScore`. (Content validation errors for `initialContent` are *not* propagated in the handler — the `UpdateContent` result is discarded; for `Hybrid`, creating a validator throws `NotImplementedException`, producing `500`.)
  - `403` — unauthenticated, missing tenant context, or missing `assessments:Create`.
  - `401` — only if IAM bypassed and `Tenant.NotFound` returned by handler.
- **Notes:** No publish endpoint exists here; the assessment remains `Draft`.

### 2. Get assessment

- **Endpoint:** `GET /assessments/{Id}`
- **Class / file:** `GetAssessmentEndpoint` — `Presentation/Endpoints/Assessments/Get/GetAssessmentEndpoint.cs`
- **Purpose:** Returns assessment metadata plus its current content snapshot, or a specific content version when `version` is supplied.
- **Auth:** Anonymous (`AllowAnonymous()`); tenant resolved from `tid` claim or `X-TenantId` header for scoping.
- **Request inputs:** `GetAssessmentRequest`
  | Location | Field | Type | Notes |
  |---|---|---|---|
  | Route | `id` | `Guid` | Assessment ID. |
  | Query | `version` | `int?` | Optional 1-based content version number. |
- **Response:** `200 OK`, `AssessmentDetailsDto`: `id (Guid)`, `title (string)`, `description (string?)`, `type (string: MCQ|Handwritten|Hybrid)`, `passingScore (decimal)`, `status (string: Draft|Published|Archived)`, `versionNumber (int)`, `content (AssessmentContent?)`.
- **Notable errors:**
  - `404` — `Assessment.NotFound`; `Assessment.VersionNotFound` when a requested version does not exist.
  - `400` — binding error for malformed `id`/`version` (ProblemDetails).
- **Notes:** `versionNumber` is `0` and `content` is `null` when no current version/content exists. Version not found is represented internally with `-1` but converted to `404`.

### 3. List assessments

- **Endpoint:** `GET /assessments`
- **Class / file:** `ListAssessmentsEndpoint` — `Presentation/Endpoints/Assessments/List/ListAssessmentsEndpoint.cs`
- **Purpose:** Returns a paginated list of assessments for the resolved tenant, ordered by title.
- **Auth:** Anonymous (`AllowAnonymous()`); tenant resolved from `tid` claim or `X-TenantId` header.
- **Request inputs (query):** `ListAssessmentsRequest`
  | Field | Type | Default | Notes |
  |---|---|---|---|
  | `page` | `int` | `1` | No FluentValidation/pagination constraint applied. |
  | `perPage` | `int` | `10` | No FluentValidation/pagination constraint applied. |
- **Response:** `200 OK`, `PagedResult<AssessmentDto>` where each item is `id (Guid)`, `title (string)`, `description (string?)`, `type (string)`, `passingScore (decimal)`, `status (string)`.
- **Notable errors:** None from handler; returns `200` with empty items when no tenant/assessments. Invalid query binding yields `400`.
- **Notes:** Sorting is `OrderBy(a => a.Title)`. There is no status/type filter.

### 4. Update assessment content

- **Endpoint:** `PUT /assessments/{AssessmentId}/content`
- **Class / file:** `UpdateAssessmentContentEndpoint` — `Presentation/Endpoints/Assessments/UpdateContent/UpdateAssessmentContent.cs`
- **Purpose:** Appends a new immutable content version snapshot to an existing assessment and makes it current.
- **Auth:** Permission `assessments:Edit` on `ResourceArn.ForAssessment(tenantId, assessmentId)` (`az:assessment:{tenantId}:assessment/{assessmentId}`).
- **Request inputs:** `UpdateAssessmentContentRequest`
  | Location | Field | Type | Notes |
  |---|---|---|---|
  | Route | `assessmentId` | `Guid` | Required, non-empty (`UpdateAssessmentContentCommandValidator`). |
  | Body | `content` | `AssessmentContent` | Required, non-null. Shape: `{ version: string (default "1.0"), items: AssessmentItem[] }`. |

  `AssessmentItem`: `{ id: string, type: "Paragraph"|"Question" (enum), renderData: object (ignored by backend), questionType?: "MCQ"|"Handwritten"|"Voice"|"Video", points?: decimal, gradingData?: { choices?: [{ id, renderData }], correctChoiceId?: string, shuffleOptions: bool, rubric?: string, aiHint?: string } }`.
- **Response:** `204 No Content` (no body). Increments version number (`existing count + 1`) and sets it as `CurrentVersionId`.
- **Notable errors:**
  - `400` — validation (`AssessmentId` empty, `Content` null) and content validation: `Assessment.Content` when a question type doesn't match the assessment type (`MCQ` only allows `MCQ` questions; `Handwritten` only `Handwritten`).
  - `403` — unauthenticated, missing/invalid tenant, or missing `assessments:Edit`.
  - `404` — `Assessment.NotFound`.
  - `409` — `Assessment.Status` ("Cannot update content of an archived assessment.").
  - `500` — component validator mismatch (`Assessment.ValidatorMismatch` is `Unexpected`) or `Hybrid` assessment: `HybridAssessmentValidator.AssessmentType` throws `NotImplementedException`.
- **Notes:** Assessment must already exist; there is no endpoint here to create submissions or publish assessments.

---

## Submissions

### 5. List submissions

- **Endpoint:** `GET /assessments/submissions`
- **Class / file:** `ListSubmissionsEndpoint` — `Presentation/Endpoints/Submissions/List/ListSubmissionsEndpoint.cs`
- **Purpose:** Returns a paginated list of submissions (excluding `InProgress`) optionally filtered by assessment and/or status, ordered by `SubmittedAt` descending.
- **Auth:** Permission `assessments:ViewSubmissions`; resource ARN is `ResourceArn.ForAssessment(tenantId, assessmentId)` when `assessmentId` is provided, otherwise `ResourceArn.ForTenant(tenantId)`.
- **Request inputs (query):** `ListSubmissionsRequest`
  | Field | Type | Default | Notes |
  |---|---|---|---|
  | `assessmentId` | `Guid?` | `null` | Optional assessment filter; also changes the permission resource scope. |
  | `status` | `string?` | `null` | Case-insensitive `SubmissionStatus` name: `InProgress`, `Submitted`, `UnderReview`, `Graded`. Unrecognized values are silently ignored (no filter); `InProgress` is always excluded anyway. |
  | `page` | `int` | `1` | No validation constraint applied. |
  | `perPage` | `int` | `10` | No validation constraint applied. |
- **Response:** `200 OK`, `PagedResult<SubmissionSummaryDto>` where each item is `id (Guid)`, `assessmentId (Guid)`, `studentId (Guid)`, `status (string)`, `totalScore (decimal?)`, `submittedAt (DateTime)`.
- **Notable errors:**
  - `403` — unauthenticated, missing tenant, or missing `assessments:ViewSubmissions` on the resolved ARN.
  - `400` — query binding error (e.g., malformed `assessmentId`).
- **Notes:** Route literal `/assessments/submissions` shadows the parameterized `GET /assessments/{Id}` for that path (ASP.NET Core gives literal segments precedence). No FluentValidation validators exist for this query.

### 6. Submit assessment

- **Endpoint:** `POST /assessments/submissions/{SubmissionId}/submit`
- **Class / file:** `SubmitAssessmentEndpoint` — `Presentation/Endpoints/Submissions/Submit/SubmitAssessment.cs`
- **Purpose:** Submits a student's responses for an in-progress submission, runs automated grading, and either finalizes the score (`Graded`) or marks it `UnderReview` when the assessment version contains handwritten/voice/video questions.
- **Auth:** Permission `assessments:Submit` on `ResourceArn.ForAssessmentSubmission(tenantId, submissionId)` (`az:submission:{tenantId}:submission/{submissionId}`).
- **Request inputs:** `SubmitAssessmentRequest`
  | Location | Field | Type | Notes |
  |---|---|---|---|
  | Route | `submissionId` | `Guid` | Submission ID; also used for authorization ARN and command. |
  | Body | `submissionId` | `Guid` | Duplicates the route parameter. |
  | Body | `responses` | `AssessmentSubmissionResponses` | `{ answers: Dictionary<string, object> }` keyed by question ID; for MCQ values are expected to be the selected `choiceId` string. |
- **Response:** `200 OK`, `SubmitAssessmentResponse`: `{ score: decimal | null, status: "Graded" | "UnderReview" }`.
- **Notable errors:**
  - `400` — domain `Submission.Empty` ("Cannot submit an empty response.") when `answers` is empty.
  - `403` — unauthenticated, missing tenant, or missing `assessments:Submit` on submission ARN.
  - `404` — `Submission.NotFound`; `Assessment.NotFound` when the assessment/version for the submission cannot be loaded.
  - `409` — `Submission.Status` ("Only in-progress submissions can be submitted.").
- **Notes:** No submission-creation endpoint exists in this module (submissions are presumably created elsewhere/by messaging). No FluentValidation validator exists; a missing/null `responses` or `answers` payload is not guarded and may produce `500`. `McqQuestionResolver` is the only registered `IQuestionResolver`; missing/unmatched answers score 0, and `score` is `null` for submissions sent to review.

---

## Deferred endpoints (MVP scope decision)

- **`POST /assessments/submissions/{id}/grade`** — **deferred.** MVP supports MCQ only, which is auto-graded by `POST /assessments/submissions/{SubmissionId}/submit`. There is no teacher manual-grading endpoint and no handwritten-answer review flow in the MVP; `UnderReview` submissions have no grading endpoint until manual question types are introduced.
