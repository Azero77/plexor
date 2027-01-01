# Course-scoped placement authorization and `/learn` routes (Option C)

**Status:** accepted (2026-12-30). Amends ADR-0017 (D2.3, D2.6) and ADR-0018 (D3.1).

## Context

Reusable course assets (videos, documents, assessments) previously used flat asset ARNs and endpoint-specific checks that could not tell which course placement a learner was accessing, allowed cross-course leakage or unvalidated attachment, exposed `CourseAssetId` and `ResourceArn` on anonymous `GET /courses/{Id}/view` responses, and left `VideoStreamAuthorization` ignoring most playback-ticket claims. `GetDocumentDownloadUrlQueryHandler` also failed to match its summary (private docs checked `documents:View` only, and `CheckActiveDocumentEnrollmentRequest` had zero callers), while `DocumentQueriesConsumer` read raw `InputPrivate`/`InputPublic` buckets instead of output/CDN delivery.

## Decision

Adopt **Option C**: **Courses decides, owning modules enforce**. Learners address content strictly by course placement (`courseId` + `resourceId`; Courses derives `sectionId` and `itemId`). Clients never supply external asset IDs.

### Routes (uniform `/learn` prefix, learner-only)
No `sectionId`, `itemId`, type segment, or `IsStaffPreview` mode branching exists inside `/learn/*`. Editing and inspecting draft/unpublished content stay on existing staff authoring endpoints (`GET /courses/{Id}`, `GET /assessments/{Id}`, `GET /documents/{Id}/download-url`, `POST /api/videos/{videoId}/playback-session`).

| Route | Host | Auth |
|---|---|---|
| `GET /learn/courses/{courseId}/resources/{resourceId}` | Courses | Enrolled learner (`courses:View` on `ResourceArn.ForLesson(...)` + `EnrollmentStatus.Active`) |
| `GET /learn/courses/{courseId}/resources/{resourceId}/preview` | Courses | `AllowAnonymous()`, requires `Course.Status == Published && resource.IsPreview == true`; rejects assessments |
| `POST /learn/courses/{courseId}/resources/{resourceId}/playback-ticket` | Courses | Enrolled learner |
| `POST /learn/courses/{courseId}/resources/{resourceId}/preview/playback-ticket` | Courses | `AllowAnonymous()`, video preview only |
| `POST /learn/courses/{courseId}/resources/{resourceId}/submissions` | Assessments | Calls Courses synchronously over the module bus (`AuthorizeCourseResourceRequest`) |

- `GET /learn/...` is a single composed read discriminated by `type`:
  - `article`: text (served locally from Courses).
  - `document`: file info + short-lived (`600s`) URL + expiry from Documents over the module bus (`GetCourseDocumentDeliveryRequest`, using `OutputPrivate` presigned URL / public CDN).
  - `video`: duration and thumbnail from `VideoCourseAsset`, no streaming URL.
  - `assessment`: info, attempt state, and sanitized questions (no `correctChoiceId`, `rubric`, `aiHint`) from Assessments over the module bus (`GetAssessmentForLearnerRequest`). `Practice` returns sanitized questions immediately without creating a submission; `Midterm`/`Final` return questions only during an active `InProgress` attempt.
- `GET /learn/...` never creates an attempt. Responses containing signed URLs or questions send `Cache-Control: no-store`. Denial or module timeout fails closed (`403`/`503`) with no partial data.
- Wait up to ~1 min eventual consistency after `EnrollmentCreatedIntegrationEvent` is acceptable for MVP (no grace bypass).
- Keep flat ADR-0018 submission lifecycle routes (`POST /assessments/submissions/{submissionId}/submit`, `GET /assessments/submissions/{submissionId}`, `GET /assessments/submissions/me`). Retire/staff-gate the flat student start route (`POST /assessments/{assessmentId}/submissions`). Autosave (`PUT .../responses`) is deferred.
- `GET /documents/{documentId}/download-url` is strictly **staff (`documents:View`) + public (`Document.IsPublic == true`) only**. Decouple enrollments from Documents and delete `CheckActiveDocumentEnrollmentRequest` / `HasActiveEnrollmentForDocumentAsync`. (Clean up the dead `DocumentPrivateCdnDomain` check in `GetDocumentDownloadUrlQueryHandler`.)

### Cross-module bus contracts (MassTransit `UsingInMemory`, explicit `Guid TenantId`, fail closed `503`)
1. `AuthorizeCourseResourceRequest(Guid TenantId, Guid? UserId, string AuthenticationMethod, Guid CourseId, Guid ResourceId, string ExpectedResourceType)`
   → `AuthorizeCourseResourceResponse(bool Allowed, string? ErrorCode, Guid? CourseAssetId, Guid? ExternalResourceId, string? CanonicalResourceArn, Guid? SectionId, Guid? CurriculumItemId)` (in `Modules/Courses/IntegrationEvents/`).
2. `GetCourseDocumentDeliveryRequest(Guid TenantId, Guid DocumentId, string? VariantName, int UrlTtlSeconds)`
   → `GetCourseDocumentDeliveryResponse(bool Found, bool IsPublic, string? FileName, string? ContentType, long? FileSizeBytes, string? DownloadUrl, DateTimeOffset? ExpiresAt, string? ErrorCode)` (in `Modules/Documents/IntegrationEvents/`).
3. Extend `DocumentExistsResponse` with `bool IsPublic` so Courses validates attachment rules against the authoritative `Documents.Document.IsPublic`.
4. `GetAssessmentForLearnerRequest(Guid TenantId, Guid UserId, Guid CourseId, Guid CurriculumResourceId, Guid AssessmentId, string PlacementAssessmentType)`
   → `GetAssessmentForLearnerResponse(bool Found, string? Title, string? Description, decimal PassingScore, int VersionNumber, string? AttemptState, Guid? ActiveSubmissionId, <SanitizedQuestionsDto>? Questions, string? ErrorCode)` (in `Modules/Assessments/IntegrationEvents/`). `PlacementAssessmentType` (`Practice | Midterm | Final`) comes from `Courses.AssessmentCourseAsset.Type` because `Assessments.Assessment.Type` only models `MCQ | Handwritten | Hybrid`.

### Course assets, reuse & attach validation
- Change unique index on `CourseAssets` from `(ResourceArn)` to `(TenantId, CourseId, ResourceArn)`. Cross-course reuse creates a course-scoped `CourseAsset` row referencing the same `ResourceArn`; never attach Course A's `CourseAssetId` inside Course B.
- Extract one shared attach-validation helper enforced by `AssignAssetToCurriculum`, `CreateCourseSectionItem`, and `UpdateCourseSectionItem`: asset exists and `asset.TenantId == tenantId`, `asset.CourseId == courseId` (`403 CourseAsset.WrongCourse`), `asset.State == Available`, and `asset.ResourceArn` matches tenant + expected service type.
- `DismissAsset` only transitions that course's `CourseAsset` row and must not delete the underlying external resource if other courses still reference the same `ResourceArn`.
- Remove the hardcoded `70` getter on `AssessmentCurriculumResource.PassingScore`.

### Preview vs storage visibility & anonymous view scrub
- Add `bool IsPreview` (default `false`) on `CurriculumResource` as the sole public-preview eligibility flag. Reject `IsPreview == true` on `AssessmentCurriculumResource`.
- Flip `DocumentCurriculumResource.IsPublic` default from `true` → `false`. Treat `IsPublic` strictly as storage-bucket routing (never as course access/preview). Reject `IsPreview == false && IsPublic == true` at attach/authoring time against the real `Documents.Document.IsPublic`. On preview, serve public bucket URL if `IsPublic == true` or a 10-minute signed URL/cookie if `IsPublic == false`.
- Keep `DocumentCurriculumResource.DocUri` internal-only; never accept client-supplied `doc://` URIs or `CourseAssetId`. Default variant comes from `DocumentCurriculumResource.VariantName`.
- Scrub `CourseAssetId` and `ResourceArn` from `GET /courses/{Id}/view` for anonymous and un-enrolled callers (return `CurriculumResourceId`, `Type`, `Order`, `DurationSeconds`, `IsPreview`).

### Assessments placement context & snapshotting
- `Assessment.PassingScore` is the single source of truth.
- Add non-nullable `CourseId`, `SectionId`, `CurriculumItemId`, `CurriculumResourceId`, and `PassingScoreSnapshot` to `AssessmentSubmission` (no `IsPreview` column; no legacy backfill since DB is undeployed per ADR-0002).
- Key `InProgress` resume and attempt checks on `(TenantId, StudentId, CourseId, CurriculumResourceId)`.
- All grading, queries, and completion handlers evaluate pass/fail against `submission.PassingScoreSnapshot`.
- On `Submit`, re-authorize the submission's stored placement via `AuthorizeCourseResourceRequest`; deny `403` and leave `InProgress` if suspended/expired. Require `Published` to start; reject `Archived`/`Unpublished` on resume/submit while grading against the pinned `AssessmentVersionId`.

### Video playback ticket & edge cookie
- `VideoStreamAuthorization` validates `TenantId`, `UserId`, `VideoId`, and `Fingerprint` (`X-Device-Id`) on every ticket, unifying expiry comparison to `now >= payload.Exp`.
- Drop `CourseId`/`ItemId` from ticket validation and `PlaybackTicketPayload` so `VideoUploading` stays decoupled from `Courses`.
- Remove caller-supplied `ForCourseVideo` from the no-ticket branch (staff `video:Stream` on `ForVideo(tenantId, videoId)` only) and remove the unused `_ticketSigner` field from `CreatePlaybackSessionQueryHandler`.
- Keep playback tickets stateless (`120s` TTL). Shorten `CloudflareCookieSigner` default `cf_video_token` TTL from `4h` → `15 min` (no edge revocation list in MVP).

### Clean-DB rollout sequence
1. Identity assignment expiry + cache eviction (ADR-0021).
2. Courses `CourseAssets` composite index + shared attach helper + `IsPreview` / `IsPublic` validation + `CourseView` scrub.
3. Documents endpoint lock + delivery/metadata bus contracts (delete `CheckActiveDocumentEnrollmentRequest`).
4. Assessments non-nullable placement + `PassingScoreSnapshot` + `POST /learn/.../submissions` + `Submit` re-check.
5. Courses `GET /learn/...`, `GET /learn/.../preview`, and `/learn/.../playback-ticket` (+ preview ticket).
6. VideoUploading ticket binding + `15 min` cookie TTL + remove `ForCourseVideo`.
7. Retire old flat student start and playback-ticket routes.

## Consequences

- `AuthorizeCourseResourceRequest` adds one in-memory synchronous hop on assessment start/submit (fails closed `503`).
- `IsStaffPreview` is intentionally omitted from `/learn` contracts; staff-scoped management routes (e.g., `video:Upload` on course ARNs) can follow the same Courses-decides pattern later.
- `SelectActiveAssignment` single-row selection stays unchanged (deferred out of scope).
