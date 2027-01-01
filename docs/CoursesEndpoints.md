# Courses Module — HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Courses/Presentation` (52 FastEndpoints endpoints) as of current source. Routes have no global prefix (mapped directly by `app.UseFastEndpoints()` in `AlphaZero.API/Program.cs`).

## Overview

- **Authorization model:** every endpoint except the five `AllowAnonymous()` endpoints (three browse and two preview) is wrapped in `AccessControl(permission, resourceArnFactory)`, evaluated by the global IAM preprocessor. The permission and resource ARN are listed per endpoint. Unless noted, errors are FastEndpoints `ProblemDetails`: `400` validation, `401` unauthenticated, `403` missing permission, `404` not found, `409` conflict, `422` unprocessable.
- **Conditional/dev behavior:** no endpoint in this module is feature-flagged. The global `Testing:BypassIAM` config swaps `IAMPreprocessor` for `IAMDevPreprocessor`. `GetCourseCatalog`, `GetCourseOverview`, `GetCourseView` are anonymous but apply visibility rules (published-only / unpublished masked as 404). `GetCourseOverview` supports `ETag` / `If-None-Match` → `304`.
- **Deferred from MVP:**
  - Lesson-specific community threads, comments, verified answers, moderation, and the Public Square (no Community module or endpoints in the MVP; ADR-0016 P3).
  - Video watch-progress sync, ≥80% watch + quiz-pass completion gate, and lesson drop-off analytics (ADR-0016 D0.1 — MVP uses the `VARBIT` completion bitmask only).
  - Bulk/batch upload endpoints (ADR-0016 D0.4 — use existing single-file upload endpoints).
  - `Grade` entity / `/courses/grades` taxonomy (ADR-0016 D0.5 — encode grade level in `Subject.Name` if desired).
  - Per-asset / per-lesson editorial `ReviewStatus` (ADR-0016 D0.8 — MVP uses course-level QA only).
- **Pagination:** `Page >= 1`, `PerPage` in `1..100` (defaults 1 / 10) on paged endpoints.
- **Note:** `docs/api-audit/02-courses.md` is stale (old `/enrollements` spelling, missing endpoints, wrong response codes). This file reflects current source.

## Quick-reference

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/courses` | `courses:Create` (tenant) | Create draft course |
| GET | `/courses` | `courses:View` (`az:course:{tid}:root`) | List courses (paged, filterable by `subjectId` & `status`) |
| GET | `/courses/catalog` | Anonymous | Browse published catalog |
| GET | `/courses/{Id}` | `courses:View` (course) | Admin course structure |
| PUT | `/courses/{CourseId}` | `courses:Edit` (course) | Update course metadata |
| DELETE | `/courses/{CourseId}` | `courses:Edit` (course) | Soft-delete course |
| GET | `/courses/{Id}/view` | Anonymous / conditional `courses:View` | Student course detail |
| GET | `/courses/{CourseId}/readiness` | `courses:View` (course) | Publishing readiness |
| GET | `/courses/{Id}/overview` | Anonymous / conditional `courses.overview:Manage` | Get course overview |
| PUT | `/courses/{Id}/overview` | `courses.overview:Manage` (course) | Upsert course overview |
| POST | `/courses/{CourseId}/access-tickets` | `courses:View` (course) | Issue stateful access ticket (dormant; superseded by `TenantUserPrincipalAssignment.ExpiresAt`, ADR-0021) |
| GET | `/learn/courses/{CourseId}/resources/{ResourceId}` | Active enrollment + `courses:View` (`lesson`) | Composed learner resource read (video, document, assessment, article) |
| GET | `/learn/courses/{CourseId}/resources/{ResourceId}/preview` | Anonymous (`Published` + `IsPreview`) | Public preview resource read (assessments rejected) |
| POST | `/learn/courses/{CourseId}/resources/{ResourceId}/playback-ticket` | Active enrollment + `courses:View` (`lesson`) | Issue 120s placement-scoped video playback ticket |
| POST | `/learn/courses/{CourseId}/resources/{ResourceId}/preview/playback-ticket` | Anonymous (`Published` + `IsPreview`) | Issue 120s anonymous preview video playback ticket |
| POST | `/courses/{CourseId}/sections` | `courses:Edit` (course) | Add section |
| PUT | `/courses/{CourseId}/sections/{SectionId}` | `courses:Edit` (course) | Rename section |
| DELETE | `/courses/{CourseId}/sections/{SectionId}` | `courses:Edit` (course) | Soft-delete section |
| POST | `/courses/{CourseId}/sections/reorder` | `courses:Edit` (course) | Reorder sections |
| POST | `/courses/{CourseId}/sections/{SectionId}/reorder` | `courses:Edit` (course) | Reorder items in section |
| POST | `/courses/{CourseId}/sections/{SectionId}/items` | `courses:Edit` (course) | Create composite item |
| PUT | `/courses/{CourseId}/sections/{SectionId}/items/{ItemId}` | `courses:Edit` (course) | Update composite item |
| DELETE | `/courses/{CourseId}/sections/{SectionId}/items/{ItemId}` | `courses:Edit` (course) | Delete composite item |
| POST | `/courses/{CourseId}/plans` | `courses:Edit` (course) | Add access plan |
| PUT | `/courses/{CourseId}/plans/{PlanId}` | `courses:Edit` (course) | Update plan |
| DELETE | `/courses/{CourseId}/plans/{PlanId}` | `courses:Edit` (course) | Remove plan |
| GET | `/courses/{CourseId}/pool` | `courses:View` (course) | List course asset pool |
| POST | `/courses/{CourseId}/pool` | `courses:Edit` (course) | Register an existing tenant resource into the course pool |
| POST | `/courses/{CourseId}/pool/{AssetId}/assign` | `courses:Edit` (course) | Assign asset to curriculum |
| DELETE | `/courses/{CourseId}/items/{ItemId}/unassign` | `courses:Edit` (course) | Unassign item, release assets |
| DELETE | `/courses/{CourseId}/pool/{AssetId}/dismiss` | `courses:Edit` (course) | Archive unused pool asset |
| PATCH | `/courses/{CourseId}/review` | `courses:Submit` (course) | Submit for review |
| PATCH | `/courses/{CourseId}/approve` | `courses:Approve` (course) | Approve course |
| PATCH | `/courses/{CourseId}/reject` | `courses:Reject` (course) | Reject to draft |
| PATCH | `/courses/{CourseId}/publish` | `courses:Publish` (course) | Publish course |
| PATCH | `/courses/{CourseId}/archive` | `courses:Edit` (course) | Archive course |
| POST | `/courses/enroll` | `courses:Enroll` (course) | Enroll student |
| GET | `/courses/enrollments/{Id}` | Owner `TenantUser` OR `enrollments:View` (`course`) | Get enrollment |
| GET | `/courses/enrollments` | Own `TenantUser` OR `enrollments:List` (`tenant`) | List student's enrollments |
| GET | `/courses/dashboard/{StudentId}` | Matching `TenantUser` (`token.UserId == StudentId`) | Student dashboard across academies |
| POST | `/courses/enrollments/{EnrollmentId}/complete` | Owner `TenantUser` OR `enrollments:Complete` (`course`) | Complete item by bit index |
| PATCH | `/courses/enrollments/{Id}/suspend` | `enrollments:Manage` (`course`) | Suspend enrollment |
| PATCH | `/courses/enrollments/{Id}/reactivate` | `enrollments:Manage` (`course`) | Reactivate enrollment |
| POST | `/courses/enrollments/{Id}/deactivate` | `enrollments:Manage` (`course`) | Deactivate enrollment |
| GET | `/courses/enrollments/{Id}/audit` | `enrollments:View` (`course`) | List enrollment audit history (staff-only) |
| POST | `/courses/subjects` | `subjects:Create` (tenant) | Create subject |
| GET | `/courses/subjects` | `subjects:List` (tenant) | List subjects (paged) |
| GET | `/courses/subjects/{id}` | `subjects:View` (subject) | Get subject |
| PUT | `/courses/subjects/{Id}` | `subjects:Edit` (tenant) | Update subject |
| DELETE | `/courses/subjects/{Id}` | `subjects:Edit` (tenant) | Soft-delete subject |
| GET | `/courses/{CourseId}/analytics` | `courses:ViewAnalytics` (course) | Course analytics |
| GET | `/courses/analytics/tenant` | `courses:ViewAnalytics` (`az:course:{tid}:root`) | Academy-wide course & enrollment counts |
| GET | `/courses/{CourseId}/students` | `courses:ViewAnalytics` (course) | Student progress list |

---

## Courses (lifecycle, browse, overview, tickets)

### 1. `POST /courses`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Create/CreateCourse.cs` (`CreateCourseEndpoint`)
- **Purpose:** Creates a new course in `Draft` status under a subject.
- **Auth:** `courses:Create` on `ResourceArn.ForTenant(tenantId)`.
- **Request body:** `CreateCourseRequest { string Title, string? Description, Guid SubjectId }` — `Title` NotEmpty, max 255; `SubjectId` NotEmpty.
- **Response:** `201 Created` + `CreateCourseResponse { Guid Id }`; `Location: courses/{id}`.
- **Errors:** `400` validation / `Course.Title`; `401` unauthenticated / `Tenant.NotFound`; `403`; `404` `Course.SubjectId` (subject not found).

### 2. `GET /courses`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/List/ListCourses.cs` (`ListCoursesEndpoint`)
- **Purpose:** Paged tenant course list / manager review queue, optionally filtered by subject and status.
- **Auth:** `courses:View` on `ResourceArn.ForServiceRoot("course", tenantId)` (`az:course:{tid}:root`).
- **Query:** `ListCoursesRequest { Guid? SubjectId, string? Status, int Page = 1, int PerPage = 10 }` — `Page >= 1`, `PerPage` 1..100, `Status` optional (`Draft | UnderReview | Approved | Published | Archived`, case-insensitive; numeric or unknown values return `400`).
- **Response:** `200 OK` `PagedResult<CourseSummaryDto>` where `CourseSummaryDto { Guid Id, string Title, string? Description, Guid SubjectId, string Status, string? RejectionReason, DateTime? RejectedOn }`.
- **Errors:** `400` paging or status validation; `401`; `403`.

### 3. `GET /courses/catalog`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Catalog/GetCourseCatalog.cs` (`GetCourseCatalogEndpoint`)
- **Purpose:** Student/prospect catalog: search/filter/sort/paged published courses. Only `Published` courses returned.
- **Auth:** `AllowAnonymous()` (published-only enforced in query).
- **Query:** `GetCourseCatalogRequest { string? Search, Guid? SubjectId, string? Sort, int Page = 1, int PerPage = 10 }` — `Page >= 1`, `PerPage` 1..100, `Sort` null or `newest`/`title` (case-insensitive).
- **Response:** `200 OK` `PagedResult<CourseCatalogItemDto>`: `{ Guid Id, string Title, string? Description, string Status, Guid SubjectId, string SubjectName, Guid? CoverImageDocumentId, int SectionCount, int ItemCount, double TotalDurationSeconds, List<CourseCatalogPlanSummaryDto> Plans, DateTime CreatedAtUtc, DateTime UpdatedAtUtc }`; plan summary `{ Guid Id, string Name }`.
- **Errors:** `400` validation (paging/sort).
- **Conditional:** Anonymous browse surface (#32).

### 4. `GET /courses/{Id}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Get/GetCourse.cs` (`GetCourseEndpoint`)
- **Purpose:** Returns full course structure (sections → items → resources) for admin/edit views.
- **Auth:** `courses:View` on `ResourceArn.ForCourse(tenantId, req.Id)`.
- **Route:** `Guid Id`; `GetCourseQueryValidator` requires non-empty.
- **Response:** `200 OK` `CourseResponse { Guid Id, string Title, string? Description, Guid SubjectId, string Status, List<SectionResponse> Sections, string? RejectionReason, DateTime? RejectedOn }`; `SectionResponse { Guid Id, string Title, int Order, List<ItemResponse> Items }`; `ItemResponse { Guid Id, string Title, string Type, int Order, int BitIndex, List<ResourceResponse> Resources }`; `ResourceResponse { string Arn, string Type, int Order, JsonElement Metadata }`.
- **Errors:** `401`; `403`; `404` `Course.NotFound`.

### 5. `PUT /courses/{CourseId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Update/UpdateCourse.cs` (`UpdateCourseEndpoint`)
- **Purpose:** Updates title/description and subject reassignment; permitted in any lifecycle state, no status change.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`; body `UpdateCourseRequest { Guid CourseId, string Title, string? Description, Guid SubjectId }` — `CourseId`/`SubjectId` NotEmpty, `Title` NotEmpty max 255.
- **Response:** `204 No Content`.
- **Errors:** `400` validation; `401`; `403`; `404` `Course.NotFound` / `Course.SubjectId`.

### 6. `DELETE /courses/{CourseId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Delete/DeleteCourse.cs` (`DeleteCourseEndpoint`)
- **Purpose:** Soft-deletes course (hidden from reads via global query filter; row/enrollments/audit retained).
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Route:** `DeleteCourseRequest { Guid CourseId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound`.

### 7. `GET /courses/{Id}/view`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/View/GetCourseView.cs` (`GetCourseViewEndpoint`)
- **Purpose:** Student-shaped course detail: curriculum tree, summary, subject name, plans, and caller's own enrollment progress overlay.
- **Auth/visibility:** `AllowAnonymous()`. Pre-request: `Published` courses viewable by anyone; unpublished states masked with `404 Course.NotFound` unless caller has `courses:View` on `ResourceArn.ForCourse(tenantId, courseId)`. Enrollment overlay only for authenticated caller's own identity.
- **Route:** `Guid Id`.
- **Response:** `200 OK` `CourseViewResponse { Guid Id, string Title, string? Description, string Status, Guid SubjectId, string SubjectName, Guid? CoverImageDocumentId, DateTime CreatedAtUtc, DateTime UpdatedAtUtc, int SectionCount, int ItemCount, double TotalDurationSeconds, List<CourseViewPlanResponse> Plans, List<CourseViewSectionResponse> Sections, CourseViewEnrollmentResponse? Enrollment }`; plans `{ Guid Id, string Name }`; sections `{ Guid Id, string Title, int Order, List<CourseViewItemResponse> Items }`; items `{ Guid Id, string Title, string Type, int Order, int BitIndex, bool IsCompleted, List<CourseViewResourceResponse> Resources }`; resources `{ Guid CurriculumResourceId, string? CourseAssetId, string? ResourceArn, string Type, int Order, double DurationSeconds }`; enrollment `{ Guid EnrollmentId, string Status, double CompletionPercentage, List<Guid> CompletedItemIds }`.
- **Errors:** `400` validation; `404` masked.
- **Conditional:** Anonymous/visibility-gated (#32).

### 8. `GET /courses/{CourseId}/readiness`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Readiness/GetCourseReadiness.cs` (`GetCourseReadinessEndpoint`)
- **Purpose:** Evaluates publishing readiness: overview completeness, sections/items, attached asset states, active pricing plan.
- **Auth:** `courses:View` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Route:** `GetCourseReadinessRequest { Guid CourseId }` — NotEmpty.
- **Response:** `200 OK` `CourseReadiness { bool CanPublish, bool CanSubmitForReview, CourseReadinessChecks Checks, IReadOnlyList<string> BlockingReasons }`; checks `{ Overview { HasTitle, HasSubject, HasDescription, HasCoverImage }, Curriculum { HasSections, HasItems, AllAttachedAssetsReady }, Commercial { HasActivePricingPlan } }`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound`.

### 9. `GET /courses/{Id}/overview`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Overview/GetCourseOverview.cs` (`GetCourseOverviewEndpoint`)
- **Purpose:** Returns course overview rich-text blocks for door/student display.
- **Auth/visibility:** `AllowAnonymous()`. Pre-request: if course overview missing → `404 CourseOverview.NotFound`; `Published` courses public; unpublished requires `courses.overview:Manage` on course ARN, otherwise masked `404 CourseOverview.NotFound`.
- **Route:** `GetCourseOverviewRequest { Guid Id }` — non-empty.
- **Response:** `200 OK` `CourseOverviewResponse { Guid CourseId, string DescriptionContent, string? TargetAudienceContent, string? LearningObjectivesContent }`; sets `Cache-Control: public, max-age=300` and `ETag`. If request `If-None-Match` matches → `304 Not Modified` with no body.
- **Errors:** `400`; `404` masked/not found.
- **Conditional:** Visibility-gated; ETag conditional response.

### 10. `PUT /courses/{Id}/overview`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Overview/UpsertCourseOverview.cs` (`UpsertCourseOverviewEndpoint`)
- **Purpose:** Creates or replaces the overview rich-text blocks.
- **Auth:** `courses.overview:Manage` on `ResourceArn.ForCourse(tenantId, req.Id)`.
- **Input:** route `Id`; body `UpsertCourseOverviewRequest { Guid Id, JsonElement DescriptionContent, JsonElement? TargetAudienceContent, JsonElement? LearningObjectivesContent }` — each required/present value must be a ProseMirror doc JSON object with `type: "doc"`; `DescriptionContent` required; `CourseId` non-empty.
- **Response:** `200 OK` empty body.
- **Errors:** `400` validation (`Course.DescriptionContent` etc.); `401`; `403`; `404` `Course.NotFound`.

### 11. `POST /courses/{CourseId}/access-tickets`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/AccessTickets/IssueAccessTicket.cs` (`IssueAccessTicketEndpoint`)
- **Purpose:** Issues a short-lived HMAC-signed access-window ticket after statefully verifying the caller's enrollment is active and within its access window. Reserved for stateless cross-module checks (recommended TTL 5–15 min; ADR-0017 D2.3). **Not** used by `playback-ticket`, which performs a direct DB active-enrollment check instead.
- **Auth:** `courses:View` on `ResourceArn.ForCourse(tenantId, req.CourseId)`; caller identity must map to non-empty tenant user id.
- **Route:** `IssueAccessTicketRequest { Guid CourseId }` with `{CourseId:guid}` constraint; non-empty.
- **Response:** `200 OK` `IssueAccessTicketResponse { string Ticket, int ExpiresInSeconds }` (TTL from `AccessTicketSettings.TtlSeconds`, default 7200).
- **Errors:** `400`; `401` (missing identity); `403`; `404` `Enrollment.NotFound`; `409` `Enrollment.AccessWindowElapsed` (lazily marks expired), `Enrollment.Suspended`, `Enrollment.Expired`, `Enrollment.NotActive`, `Tenant.Required`.

### 12. Placement-addressed `/learn` & Public Preview endpoints *(replaces retired `POST /courses/{CourseId}/sections/{SectionId}/items/{ItemId}/playback-ticket`)*
- **Retired legacy route:** `POST /courses/{CourseId}/sections/{SectionId}/items/{ItemId}/playback-ticket` was retired in favor of the placement-addressed `/learn` routes below (ADR-0020).
- **`GET /learn/courses/{CourseId}/resources/{ResourceId}`** (`GetLearnResourceEndpoint`, `Presentation/Learn/GetLearnResourceEndpoint.cs`): derives placement from `resourceId`, verifies active enrollment and `courses:View` on `ResourceArn.ForLesson`, and returns a type-discriminated `LearnResourceResponse` (sets `Cache-Control: no-store` when required). Errors: `401`, `403`, `404`, `409`, `503`.
- **`GET /learn/courses/{CourseId}/resources/{ResourceId}/preview`** (`GetLearnResourcePreviewEndpoint`, `AllowAnonymous()`): serves published preview resources (`Course.Status == Published && resource.IsPreview == true`), rejects assessments, zero IAM/enrollment checks. Errors: `403`, `404`, `409`, `503`.
- **`POST /learn/courses/{CourseId}/resources/{ResourceId}/playback-ticket`** (`IssueLearnPlaybackTicketEndpoint`): derives placement from `resourceId`, verifies active enrollment and `courses:View` on `ResourceArn.ForLesson`, mints a 120s stateless HMAC playback ticket (`Cache-Control: no-store`). Response: `IssuePlaybackTicketResponse { string Ticket, Guid VideoId, int ExpiresInSeconds }`. Errors: `400`, `401`, `403`, `404`, `409`.
- **`POST /learn/courses/{CourseId}/resources/{ResourceId}/preview/playback-ticket`** (`IssuePreviewPlaybackTicketEndpoint`, `AllowAnonymous()`): mints a 120s preview playback ticket strictly for published preview video resources (`Cache-Control: no-store`). Errors: `400`, `403`, `404`, `409`.

---

## Sections & curriculum ordering

### 13. `POST /courses/{CourseId}/sections`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/AddSection/AddSection.cs` (`AddSectionEndpoint`)
- **Purpose:** Appends a numbered section to a course.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`; body `AddSectionRequest { Guid CourseId, string Title }` — `CourseId` NotEmpty, `Title` NotEmpty max 200.
- **Response:** `204 No Content` (current implementation; audit's `201` is stale).
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound`.

### 14. `PUT /courses/{CourseId}/sections/{SectionId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Sections/RenameCourseSection.cs` (`RenameCourseSectionEndpoint`)
- **Purpose:** Renames a section in place; items and bit indexes unchanged.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`, `SectionId`; body `RenameCourseSectionRequest { Guid CourseId, Guid SectionId, string Title }` — IDs NotEmpty, `Title` NotEmpty max 256.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound` / `Course.Section`.

### 15. `DELETE /courses/{CourseId}/sections/{SectionId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Sections/DeleteCourseSection.cs` (`DeleteCourseSectionEndpoint`)
- **Purpose:** Soft-deletes section; items become inactive, other sections' ordering/bit indexes stable, progress recomputed without losing earned completion.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `DeleteCourseSectionRequest { Guid CourseId, Guid SectionId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound` / `Course.Section`.

### 16. `POST /courses/{CourseId}/sections/reorder`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Reorder/Sections/ReorderSections.cs` (`ReorderSectionsEndpoint`)
- **Purpose:** Reorders sections in a draft course.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`; body `ReorderSectionsRequest { Guid CourseId, List<Guid> SectionIds }` — IDs non-empty, non-empty list with no `Guid.Empty` and no duplicates.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound`; `409` `Course.Status` (cannot reorder once published).

### 17. `POST /courses/{CourseId}/sections/{SectionId}/reorder`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Reorder/Items/ReorderItems.cs` (`ReorderItemsEndpoint`)
- **Purpose:** Reorders curriculum items within a section.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`, `SectionId`; body `ReorderItemsRequest { Guid CourseId, Guid SectionId, List<Guid> ItemIds }` — IDs non-empty, list non-empty/no `Guid.Empty`/no duplicates.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound` / `Course.Section`.

---

## Curriculum items (composite content)

### 18. `POST /courses/{CourseId}/sections/{SectionId}/items`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Items/CreateCourseSectionItem.cs` (`CreateCourseSectionItemEndpoint`)
- **Purpose:** Appends a composite content item (`Video`, `Document`, `Article`, `Quiz`) to a section and manages asset ref counts.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`, `SectionId`; body `CreateCourseSectionItemRequest { Guid CourseId, Guid SectionId, string Title, string MainType, JsonElement Content }` — IDs NotEmpty, `Title` NotEmpty max 256, `MainType` NotEmpty and one of `Video`/`Document`/`Article`/`Quiz`.
- **Response:** `201 Created` + `CurriculumItemDto { Guid Id, Guid SectionId, string Title, string MainType, int Order, int BitIndex, JsonElement Content, List<CurriculumResourceDto>? Resources }`; resource `{ Guid Id, int Order, string ResourceType, Guid? CourseAssetId, double? DurationSeconds, string? DocumentTitle, string? DocumentType, bool? IsPublic, string? VariantName, string? DocUri, string? TextContent, int? PassingScore }`.
- **Errors:** `400` validation / `CurriculumItem.InvalidMainType`; `401`; `403`; `404` `Course.NotFound` / `Course.Section` / `CourseAsset.NotFound`; `409` `CourseAsset.State` (asset not available).

### 19. `PUT /courses/{CourseId}/sections/{SectionId}/items/{ItemId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Items/UpdateCourseSectionItem.cs` (`UpdateCourseSectionItemEndpoint`)
- **Purpose:** Updates item title/type/content and reconciles asset ref counts; BitIndex unchanged.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route IDs; body `UpdateCourseSectionItemRequest { Guid CourseId, Guid SectionId, Guid ItemId, string Title, string MainType, JsonElement Content }` — IDs NotEmpty, `Title` NotEmpty max 256, `MainType` same enum.
- **Response:** `200 OK` `CurriculumItemDto` (same shape as #18).
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound` / `Course.Section` / `CurriculumItem.NotFound` / `CourseAsset.NotFound`; `409` `CourseAsset.State`.

### 20. `DELETE /courses/{CourseId}/sections/{SectionId}/items/{ItemId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Items/DeleteCourseSectionItem.cs` (`DeleteCourseSectionItemEndpoint`)
- **Purpose:** Soft-deletes item, releases asset references to pool, permanently burns its bit index.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `DeleteCourseSectionItemRequest { Guid CourseId, Guid SectionId, Guid ItemId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound` / `Course.Section` / `CurriculumItem.NotFound`.

---

## Plans

### 21. `POST /courses/{CourseId}/plans`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Plans/AddPlan/AddPlan.cs` (`AddPlanEndpoint`)
- **Purpose:** Adds an access plan referencing a pre-created Identity principal; optional access window (days) expires plan enrollments.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`; body `AddPlanRequest { Guid CourseId, string Name, Guid PrincipalId, int? AccessWindowDays }` — `CourseId`/`PrincipalId` NotEmpty, `Name` NotEmpty max 128; `AccessWindowDays` if set must be >= 1.
- **Response:** `200 OK` `AddPlanResponse { Guid PlanId }`.
- **Errors:** `400` validation / `Principal.Deleted` / `Course.PlanName` / `Course.PlanAccessWindow`; `401`; `403`; `404` `Course.NotFound` / `Principal.NotFound`; `409` `Course.PlanExists` / `Course.PlanPrincipalExists`.

### 22. `PUT /courses/{CourseId}/plans/{PlanId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Plans/UpdatePlan/UpdatePlan.cs` (`UpdatePlanEndpoint`)
- **Purpose:** Updates plan name or access window (`PrincipalId` immutable; null window clears it to unlimited).
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`, `PlanId`; body `UpdatePlanRequest { Guid CourseId, Guid PlanId, string Name, int? AccessWindowDays }` — IDs NotEmpty, `Name` NotEmpty max 128; window >= 1 if present.
- **Response:** `204 No Content`.
- **Errors:** `400` / `Course.PlanName` / `Course.PlanAccessWindow`; `401`; `403`; `404` `Course.NotFound` / `Course.Plan`.

### 23. `DELETE /courses/{CourseId}/plans/{PlanId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Plans/RemovePlan/RemovePlan.cs` (`RemovePlanEndpoint`)
- **Purpose:** Removes a plan option from the course.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `RemovePlanRequest { Guid CourseId, Guid PlanId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound` / `Course.Plan`.

---

## Asset pool

### 24. `GET /courses/{CourseId}/pool`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Pool/GetCoursePool.cs` (`GetCoursePoolEndpoint`)
- **Purpose:** Lists assets in the course asset pool (available by default; include assigned/in-use when requested).
- **Auth:** `courses:View` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Query:** `GetCoursePoolRequest { Guid CourseId, bool IncludeAssigned = false, bool IncludeInUse = false }` — `CourseId` NotEmpty; `IncludeAssigned || IncludeInUse` maps to `IncludeAssigned` in query.
- **Response:** `200 OK` `List<CourseAssetDto>`: `{ Guid Id, string Title, string AssetType, string State, string ResourceArn, DateTime UploadedAt, TimeSpan? Duration, string? ThumbnailUrl, string? FileName, int? QuestionsNumber }`.
- **Errors:** `400`; `401`; `403`.

### 24b. `POST /courses/{CourseId}/pool`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Pool/RegisterPoolAsset.cs` (`RegisterPoolAssetEndpoint`)
- **Purpose:** Attaches an existing Video, Document, or Assessment owned by the same tenant to the course pool without re-uploading. Idempotent on `(TenantId, CourseId, ResourceArn)` (ADR-0022).
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`; body `RegisterPoolAssetRequest { Guid CourseId, string ResourceArn }`.
- **Response:** `200 OK` `RegisterPoolAssetResponse { Guid AssetId }`.
- **Errors:** `400` validation failure; `401` unauthenticated; `403` missing `courses:Edit` or cross-tenant ARN; `404` course or underlying resource not found.

### 25. `POST /courses/{CourseId}/pool/{AssetId}/assign`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Pool/AssignAsset.cs` (`AssignAssetEndpoint`)
- **Purpose:** Creates a curriculum item from an available pool asset and marks the asset `InUse`.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** route `CourseId`, `AssetId`; body `AssignAssetRequest { Guid CourseId, Guid AssetId, Guid SectionId, string Title, JsonElement? Metadata }` — `CourseId`/`SectionId`/`AssetId` NotEmpty, `Title` NotEmpty max 256.
- **Response:** `200 OK` `AssignAssetResponse { Guid ItemId }`.
- **Errors:** `400`; `401`; `403`; `404` course/section/asset not found; `409` asset not in `Available` state.

### 26. `DELETE /courses/{CourseId}/items/{ItemId}/unassign`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Pool/UnassignAsset.cs` (`UnassignAssetEndpoint`)
- **Purpose:** Removes curriculum item and transitions all attached assets back to `Available` in the pool.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `UnassignAssetRequest { Guid CourseId, Guid ItemId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound` / item not found.

### 27. `DELETE /courses/{CourseId}/pool/{AssetId}/dismiss`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/Pool/DismissAsset.cs` (`DismissAssetEndpoint`)
- **Purpose:** Transitions an unused pool asset to `Archived`, removing it from the pool.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `DismissAssetRequest { Guid CourseId, Guid AssetId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` asset not found; `409` cannot dismiss asset currently in use.

---

## Course state transitions

### 28. `PATCH /courses/{CourseId}/review`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/State/SubmitForReview.cs` (`SubmitForReviewEndpoint`)
- **Purpose:** Transitions `Draft` → `UnderReview`.
- **Auth:** `courses:Submit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `SubmitForReviewRequest { Guid CourseId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400` `Course.Empty` (no content); `401`; `403`; `404` `Course.NotFound`; `409` `Course.Status` (only draft reviewable).

### 29. `PATCH /courses/{CourseId}/approve`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/State/Approve.cs` (`ApproveCourseEndpoint`)
- **Purpose:** Transitions `UnderReview` → `Approved`, clears any prior rejection feedback, and publishes `CourseApprovedIntegrationEvent` via the module outbox.
- **Auth:** `courses:Approve` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `ApproveCourseRequest { Guid CourseId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `401`; `403`; `404` `Course.NotFound`; `409` `Course.Status`.

### 30. `PATCH /courses/{CourseId}/reject`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/State/Reject.cs` (`RejectCourseEndpoint`)
- **Purpose:** Rejects a course under review back to `Draft`, persists trimmed `RejectionReason` and `RejectedOn` (cleared on next submit-for-review / approve / publish; ADR-0016 D0.8), and publishes `CourseRejectedIntegrationEvent` via the module outbox.
- **Auth:** `courses:Reject` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `RejectCourseRequest { Guid CourseId, string Reason }` — `CourseId` NotEmpty, `Reason` NotEmpty / non-whitespace.
- **Response:** `204 No Content`.
- **Errors:** `400` `Course.RejectionReason`; `401`; `403`; `404` `Course.NotFound`; `409` `Course.Status`.

### 31. `PATCH /courses/{CourseId}/publish`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/State/Publish.cs` (`PublishCourseEndpoint`)
- **Purpose:** Publishes course (`Draft`/`Approved` → `Published`), making it discoverable/enrollable. Calls `PublishCourseCommand(..., CanDirectPublish: true)`.
- **Auth:** `courses:Publish` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `PublishCourseRequest { Guid CourseId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400` `Course.NoPlans`; `401`; `403`; `404` `Course.NotFound`; `409` `Course.Status`; `422` `Course.NotReady` (readiness checks failed).

### 32. `PATCH /courses/{CourseId}/archive`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Courses/State/Archive.cs` (`ArchiveCourseEndpoint`)
- **Purpose:** Retires a course to `Archived`, retaining data and enrollments.
- **Auth:** `courses:Edit` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** `ArchiveCourseRequest { Guid CourseId }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Course.NotFound`; `409` `Course.Status` (already archived).

---

## Enrollments & progress

### 33. `POST /courses/enroll`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/Enroll/EnrollInCourse.cs` (`EnrollInCourseEndpoint`)
- **Purpose:** Enrolls a student in a course and initializes progress bitmask.
- **Auth:** `courses:Enroll` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Input:** body `EnrollInCourseRequest { Guid StudentId, Guid CourseId }` — both NotEmpty.
- **Response:** `201 Created` + `EnrollInCourseResponse { Guid EnrollmentId }`; `Location: /courses/enrollments/{id}`.
- **Errors:** `400`; `401` / `Tenant.NotFound`; `403`; `404` `Course.NotFound`; `409` `Enrollment.Exists`.

### 34. `GET /courses/enrollments/{Id}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/Get/GetEnrollment.cs` (`GetEnrollmentEndpoint`)
- **Purpose:** Returns enrollment details and completion stats.
- **Auth:** Owner `TenantUser` (`enrollment.StudentId == caller.UserId`) OR staff holding `enrollments:View` resolved against parent `ResourceArn.ForCourse(tenantId, enrollment.CourseId)` (ADR-0017 D2.2).
- **Route:** `GetEnrollmentRequest { Guid Id }` — NotEmpty.
- **Response:** `200 OK` `EnrollmentResponse { Guid Id, Guid StudentId, Guid CourseId, string Status, int CompletedItemsCount, int ActiveItemsCount, double CompletionPercentage, DateTime EnrolledOn, Guid TenantId, DateTime? LastStatusChangedOn, Guid? LastStatusChangedBy }`.
- **Errors:** `400`; `401`; `403`; `404` `Enrollment.NotFound`.

### 35. `GET /courses/enrollments`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/List/ListStudentEnrollments.cs` (`ListStudentEnrollmentsEndpoint`)
- **Purpose:** Paged tenant-scoped list of a student's enrollments (any status).
- **Auth:** Self-service `TenantUser` reads own enrollments (`StudentId` omitted or equal to `caller.UserId`); staff or cross-student reads require `enrollments:List` on `ResourceArn.ForTenant(tenantId)` (ADR-0017 D2.2).
- **Query:** `ListStudentEnrollmentsRequest { Guid? StudentId, int Page = 1, int PerPage = 10 }` — `StudentId` defaults to caller id for `TenantUser`, required (`NotEmpty`) for staff; paging bounds as above.
- **Response:** `200 OK` `PagedResult<EnrollmentDto>` (`EnrollmentDto` has `Id`, `StudentId`, `CourseId`, `Status`, `CompletedItemsCount`, `ActiveItemsCount`, `CompletionPercentage`, `EnrolledOn`, `TenantId`, `LastStatusChangedOn`, `LastStatusChangedBy`).
- **Errors:** `400` (StudentId required for staff / paging); `401`; `403`.

### 36. `GET /courses/dashboard/{StudentId}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/Dashboard/GetStudentDashboard.cs` (`GetStudentDashboardEndpoint`)
- **Purpose:** Student learning dashboard across all academies (tenants), grouped by academy (ADR-0001 cross-Academy read preserved).
- **Auth:** Authenticated `TenantUser` where `token.UserId == StudentId` (`403` otherwise; ADR-0017 D2.2).
- **Route:** `GetStudentDashboardRequest { Guid StudentId }` — NotEmpty.
- **Response:** `200 OK` `DashboardResponse { Dictionary<Guid, List<EnrollmentDto>> Academies }` where dashboard `EnrollmentDto { Guid EnrollmentId, Guid CourseId, string Status, int CompletedItemsCount, int ActiveItemsCount, double CompletionPercentage, DateTime EnrolledOn }`.
- **Errors:** `400`; `401`; `403`.

### 37. `POST /courses/enrollments/{EnrollmentId}/complete`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/CompleteItem/CompleteItem.cs` (`CompleteItemEndpoint`)
- **Purpose:** Marks a curriculum item completed by setting its progress bit (`BitIndex`), not an item ID. Legacy misspelled `/enrollements/...` route was removed.
- **Auth:** Owner `TenantUser` (`enrollment.StudentId == caller.UserId`) OR staff holding `enrollments:Complete` resolved against parent `ResourceArn.ForCourse(tenantId, enrollment.CourseId)` (ADR-0017 D2.2).
- **Input:** route `EnrollmentId`; body `CompleteItemRequest { Guid EnrollmentId, int BitIndex }` — `EnrollmentId` NotEmpty, `BitIndex >= 0`.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Enrollment.NotFound` / `Course.Item`; `409` `Enrollment.Status` (inactive enrollment).

### 38. `PATCH /courses/enrollments/{Id}/suspend`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/Suspend/SuspendEnrollment.cs` (`SuspendEnrollmentEndpoint`)
- **Purpose:** Support/billing reversible pause of enrollment access; idempotent, progress retained. Actor guard admits system service or access-controlled staff caller.
- **Auth:** `enrollments:Manage` resolved against parent `ResourceArn.ForCourse(tenantId, enrollment.CourseId)` (granted to `TenantAdminAccess`, `TenantCourseManagerAccess`, `CourseWorkerAccess`, `TenantSupportAccess`; ADR-0018 D3.2). If the enrollment does not exist, evaluated against `ResourceArn.ForTenant(tenantId)` before returning `404`.
- **Input:** route `Id`; body `SuspendEnrollmentRequest { Guid Id, string? Reason }` — `Id` NotEmpty, `Reason` max 512.
- **Response:** `204 No Content` (also when already suspended).
- **Errors:** `400`; `401`; `403`; `404` `Enrollment.NotFound`; `409` `Enrollment.InvalidTransition`.

### 39. `PATCH /courses/enrollments/{Id}/reactivate`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/Reactivate/ReactivateEnrollment.cs` (`ReactivateEnrollmentEndpoint`)
- **Purpose:** Reactivates a suspended, deactivated, or expired enrollment; idempotent, progress preserved. Actor guard as above.
- **Auth:** `enrollments:Manage` resolved against parent `ResourceArn.ForCourse(tenantId, enrollment.CourseId)` (ADR-0018 D3.2). If the enrollment does not exist, evaluated against `ResourceArn.ForTenant(tenantId)` before returning `404`.
- **Input:** `ReactivateEnrollmentRequest { Guid Id }` — NotEmpty.
- **Response:** `204 No Content` (also when already active).
- **Errors:** `400`; `401`; `403`; `404` `Enrollment.NotFound`; `409` `Enrollment.InvalidTransition`.

### 40. `POST /courses/enrollments/{Id}/deactivate`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/Deactivate/DeactivateEnrollment.cs` (`DeactivateEnrollmentEndpoint`)
- **Purpose:** Support/admin deactivation of enrollment; idempotent, progress retained for reactivation. Uses `DeactivateEnrollmentByIdCommand`, which records the caller's real actor ID (not `null`) on `LastStatusChangedBy` and the `EnrollmentAuditEntries` row.
- **Auth:** `enrollments:Manage` resolved against parent `ResourceArn.ForCourse(tenantId, enrollment.CourseId)` (ADR-0018 D3.2). If the enrollment does not exist, evaluated against `ResourceArn.ForTenant(tenantId)` before returning `404`.
- **Input:** `DeactivateEnrollmentRequest { Guid Id }` — NotEmpty.
- **Response:** `204 No Content` (also when already inactive).
- **Errors:** `400`; `401`; `403`; `404` `Enrollment.NotFound`.

### 40b. `GET /courses/enrollments/{Id}/audit`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Enrollments/Audit/GetEnrollmentAudit.cs` (`GetEnrollmentAuditEndpoint`)
- **Purpose:** Staff-only paged lifecycle audit log for an enrollment, ordered newest first (ADR-0018 D3.2).
- **Auth:** `enrollments:View` resolved against parent `ResourceArn.ForCourse(tenantId, enrollment.CourseId)` (Students receive `403`). If the enrollment does not exist, evaluated against `ResourceArn.ForTenant(tenantId)` before returning `404`.
- **Query:** `GetEnrollmentAuditRequest { Guid Id, int Page = 1, int PerPage = 25 }` — `Id` NotEmpty, `Page >= 1`, `PerPage` 1..100.
- **Response:** `200 OK` `PagedResult<EnrollmentAuditEntryDto>` where `EnrollmentAuditEntryDto { Guid Id, string EventKind, Guid? ActorId, DateTime OccurredOn, Dictionary<string, string> Metadata }`.
- **Errors:** `400` validation / paging bounds; `401`; `403`; `404` `Enrollment.NotFound`.

---

## Subjects

### 41. `POST /courses/subjects`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Subjects/Create/CreateSubject.cs` (`CreateSubjectEndpoint`)
- **Purpose:** Creates a subject/category for the current tenant.
- **Auth:** `subjects:Create` on `ResourceArn.ForTenant(tenantId)`.
- **Input:** `CreateSubjectRequest { string Name, string? Description }` — `Name` NotEmpty max 200; `Description` max 1000.
- **Response:** `201 Created` + `CreateSubjectResponse { Guid Id }`; `Location: /courses/subjects/{id}`.
- **Errors:** `400` validation / `Subject.Validation`; `401` / `Tenant.NotFound`; `403`.

### 42. `GET /courses/subjects`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Subjects/List/ListSubjects.cs` (`ListSubjectsEndpoint`)
- **Purpose:** Paged list of tenant subjects.
- **Auth:** `subjects:List` on `ResourceArn.ForTenant(tenantId)`.
- **Query:** `ListSubjectsRequest { int Page = 1, int PerPage = 10 }` — paging bounds.
- **Response:** `200 OK` `PagedResult<SubjectDto>` where `SubjectDto { Guid Id, string Name, string? Description }`.
- **Errors:** `400`; `401`; `403`.

### 43. `GET /courses/subjects/{id}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Subjects/Get/GetSubject.cs` (`GetSubjectEndpoint`)
- **Purpose:** Returns a subject by ID.
- **Auth:** `subjects:View` on `ResourceArn.ForSubject(tenantId, req.Id)`.
- **Route:** `GetSubjectRequest { Guid Id }` — non-empty.
- **Response:** `200 OK` `SubjectDto { Guid Id, string Name, string? Description }`.
- **Errors:** `400`; `401`; `403`; `404` subject not found.

### 44. `PUT /courses/subjects/{Id}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Subjects/Update/UpdateSubject.cs` (`UpdateSubjectEndpoint`)
- **Purpose:** Renames/updates subject; courses referencing it retain the new label.
- **Auth:** `subjects:Edit` on `ResourceArn.ForTenant(tenantId)`.
- **Input:** route `Id`; body `UpdateSubjectRequest { Guid Id, string Name, string? Description }` — `SubjectId` NotEmpty, `Name` NotEmpty max 255.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Subject.NotFound`.

### 45. `DELETE /courses/subjects/{Id}`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Subjects/Delete/DeleteSubject.cs` (`DeleteSubjectEndpoint`)
- **Purpose:** Soft-deletes subject; refused while any live course references it.
- **Auth:** `subjects:Edit` on `ResourceArn.ForTenant(tenantId)`.
- **Input:** `DeleteSubjectRequest { Guid Id }` — NotEmpty.
- **Response:** `204 No Content`.
- **Errors:** `400`; `401`; `403`; `404` `Subject.NotFound`; `409` `Subject.InUse`.

---

## Analytics

### 46. `GET /courses/{CourseId}/analytics`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Analytics/GetCourseAnalytics.cs` (`GetCourseAnalyticsEndpoint`)
- **Purpose:** Returns total enrollments, average completion, and per-item completion stats.
- **Auth:** `courses:ViewAnalytics` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Route:** `GetCourseAnalyticsRequest { Guid CourseId }` — NotEmpty.
- **Response:** `200 OK` `CourseAnalyticsDto { Guid CourseId, int TotalEnrollments, double AverageCompletionPercentage, List<ItemCompletionDto> ItemCompletionRates }`; item `{ int BitIndex, int CompletedCount, double CompletionPercentage }`.
- **Errors:** `400`; `401`; `403`; `404` `CourseAnalytics.NotFound`.

### 47. `GET /courses/analytics/tenant`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Analytics/GetTenantAnalytics.cs` (`GetTenantAnalyticsEndpoint`)
- **Purpose:** Lightweight Academy-wide course and enrollment status totals for Tenant Admin oversight (ADR-0016 D0.12, ADR-0018 D3.2).
- **Auth:** `courses:ViewAnalytics` on `ResourceArn.ForServiceRoot("course", tenantId)` (`az:course:{tid}:root`; granted to `TenantAdminAccess` and `TenantCourseManagerAccess`).
- **Response:** `200 OK` `TenantAnalyticsDto { Guid TenantId, int TotalCourses, int PublishedCourses, int DraftCourses, int UnderReviewCourses, int TotalEnrollments, int ActiveEnrollments, int SuspendedEnrollments, int ExpiredEnrollments, int InactiveEnrollments }`.
- **Errors:** `401`; `403`; `409` `Tenant.Required`.

### 48. `GET /courses/{CourseId}/students`
- **File:** `src/alphazero-api/Modules/Courses/Presentation/Analytics/ListStudentProgress.cs` (`ListStudentProgressEndpoint`)
- **Purpose:** Paginated list of course enrollments with completion percentages.
- **Auth:** `courses:ViewAnalytics` on `ResourceArn.ForCourse(tenantId, req.CourseId)`.
- **Query:** `ListStudentProgressRequest { Guid CourseId, int Page = 1, int PerPage = 10 }` — `CourseId` NotEmpty; paging bounds.
- **Response:** `200 OK` `PagedResult<EnrollmentDto>` (full enrollment DTO shape from `GetEnrollment`, including `Id`, `StudentId`, `CourseId`, `Status`, counts, percentage, dates, tenant/audit fields).
- **Errors:** `400`; `401`; `403`.
