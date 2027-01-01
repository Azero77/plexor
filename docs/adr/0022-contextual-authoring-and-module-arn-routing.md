# Contextual authoring authorization, module-prefixed ARN routing, and one-step principal onboarding

**Status:** accepted (2026-12-31). Amends ADR-0017 (D2.1) and extends ADR-0020.

## Context

After shipping course-scoped learner access (ADR-0020) and time-bound assignment expiry (ADR-0021), the **course-manager authoring journey** still suffered from four concrete misalignments:

1. **Single `PrincipalScope` locks out course-scoped managers on flat endpoints:** `ManagedPolicy.GetPolicyStatements` has no per-statement `Resources`, so every statement inherits the principal's single `PrincipalScope`. A principal scoped to `az:*:{tid}:courses/course/{courseId}/*` cannot call flat `video:Upload`, `documents:Upload`, `assessments:Create`, `video:View/Edit/Delete/Stream`, `documents:View/Delete`, or `assessments:View/Edit/Publish/Archive/ViewSubmissions` routes.
2. **Duplicating CRUD endpoints inside `Courses` does not scale:** Cloning every `VideoUploading`, `Documents`, and `Assessments` endpoint under `/courses/{courseId}/...` would explode surface area across every future container module (`Library`, `LiveSessions`, etc.).
3. **Seeded policy & Identity onboarding gaps:** `CourseWorkerAccess` and `TeacherAccess` lacked `video:Stream` (and `TeacherAccess` lacked `video:Upload` and `documents:Upload`). `Identity` lacked `GET /identity/policies/managed`, `CreateManagedPolicy` defaulted all new policies to `TenantAssignable`, `CreatePrincipal` permitted `PrincipalType.User` with `PrincipalScope == null` (un-loginable) and required multiple non-atomic calls to attach policies.
4. **Asset pool gaps:** Only `VideoCourseAsset` had an automatic creation consumer (`CreateVideoCourseAsset` also reused `VideoId` as `CourseAsset.Id`, blocking multi-course reuse). `Documents` and `Assessments` had no pool-creation flow, and flat `POST /api/video-uploading/upload` did not validate `TargetResourceArn`'s tenant ownership.

## Decision

### 1. Module-prefixed `ResourcePath` grammar (amends ADR-0017 D2.1 — Option B)
Keep the 4-segment `az:{service}:{tenantId}:{resourcePath}` structure, and prefix every `ResourcePath` with its owning **plural module key** so `arn.ResourcePath.Split('/')[0]` directly identifies the owning module for routing:

| Module key | Examples |
|---|---|
| `courses` | `courses/course/{id}`, `courses/course/{cid}/section/{sid}`, `courses/course/{cid}/section/{sid}/lesson/{lid}`, `courses/course/{cid}/video/{vid}`, `courses/course/{cid}/section/{sid}/assessment/{aid}`, `courses/subject/{id}`, `courses/enrollment/{id}` |
| `videos` | `videos/video/{id}` |
| `documents` | `documents/document/{id}` |
| `assessments` | `assessments/assessment/{id}`, `assessments/submission/{id}` |
| `libraries` | `libraries/library/{id}`, `libraries/batch/{batchId}/code/{codeId}` (or `libraries/code/{id}`) |
| `identity` | `identity/principal/{id}`, `identity/policy/{id}`, `identity/user/{id}` |
| `tenants` | `tenants/tenant/{id}` |
| `platform` | `platform/root` (outside-tenant platform sentinel remains `global`) |

- Service collection roots (`ForServiceRoot(service, tid)`) keep `az:{service}:{tid}:root` on `GET /courses`, `GET /courses/analytics`, and `GET /assessments`; `Create`/`Upload` endpoints stay on `ForTenant(tid)`.
- Because production DB is undeployed (ADR-0002), update all `ResourceArn` factories, hardcoded path checks (`VideoProgressHub`, `TenantUserPrincipalAssignmentRepository`, `PolicyEvaluatorService`), `TenantUserAuthorizationStrategy` tenant-root expansion, `CoursePlanCatalogSnapshotQueryService` / `CoursePlanSelector` / `Course.cs` ARN parsers, and tests cleanly in one migration pass.

### 2. Single-source endpoints + targeted contextual authorization router (Option 1 + R2)
Owning modules (`VideoUploading`, `Documents`, `Assessments`) **keep their endpoints once** and never reference `Courses` directly. Flat collection `LIST` endpoints (`GET /api/video-uploading/debug/videos`, `GET /api/documents`, `GET /assessments`, and unfiltered `GET /assessments/submissions`) remain tenant-wide only; course-scoped managers list course assets via `GET /courses/{courseId}/pool` (and `GET /assessments/submissions` supports contextual checks when `AssessmentId` is provided).

**Shared contracts** in `AlphaZero.Shared.Authorization`:
```csharp
public sealed record AuthorizeContextualActionRequest(
    Guid TenantId,
    Guid? UserId,
    string AuthenticationMethod,
    string ContextResourceArn,   // Untrusted lookup hint (e.g. az:course:{tid}:courses/course/{courseId})
    string? TargetResourceArn,   // Null on Create/Upload; server-derived flat ARN on existing resources
    string RequiredPermission,   // Hardcoded by owning endpoint (never client-supplied)
    bool IsMutating = false);    // True for Edit/Publish/Archive/Delete (shared-asset protection)

public sealed record AuthorizeContextualActionResponse(
    bool Allowed,
    string? ErrorCode = null,
    bool IsSharedAcrossContainers = false);
```

**Routing mechanism (`IContextualAuthorizationRouter` — avoiding MassTransit fan-out):**
- In MassTransit `UsingInMemory`, publishing/requesting one message type across multiple `IConsumer<T>` implementations fans out to all of them.
- Instead, `IContextualAuthorizationRouter` parses `ContextResourceArn`, extracts `moduleKey = contextArn.ResourcePath.Split('/')[0]`, and dispatches via `moduleBus.CreateRequestClient<AuthorizeContextualActionRequest>(new Uri($"queue:auth-{moduleKey}"), TimeSpan.FromSeconds(5))`.
- Timeout, missing queue, or consumer error fails closed (`503`).
- Each container module binds one receive endpoint (`queue:auth-courses`, later `queue:auth-libraries`, etc.) hosting its single `AuthorizeContextualActionConsumer`.
- Remove the unused `IArnResolver` / `CourseArnResolver` stub so there is only one contextual-authorization abstraction.

### 3. Mandatory security invariants (untrusted context hint)
`ContextResourceArn` (`targetResourceArn` on Create/Upload, or `X-Context-Resource-Arn` header on existing-asset operations) is **strictly an untrusted lookup hint**, never proof of access:

1. **Hardcoded permission & server-derived target:** Owning endpoints hardcode `RequiredPermission` and derive `TargetResourceArn` from their own route/DB row — never from client payloads.
2. **Explicit `Deny` bypass guard:** `PolicyEvaluationEngine` must distinguish explicit deny (`Access.ExplicitDeny`) from implicit deny (`Access.Denied`). Contextual fallback runs **only on implicit deny**, never after an explicit `Deny` on the flat resource.
3. **Cross-tenant spoofing guard:** Verify `contextArn.TenantId == callerTenantId` and `targetArn.TenantId == callerTenantId` **before** flat or contextual evaluation (even for tenant-wide admins).
4. **Uniform `403` oracle guard:** Evaluate caller permission on `ContextResourceArn` **and** active container membership *before* checking `IsSharedAcrossContainers`. Return uniform `403 Access.Denied` on permission or membership failure; return `409 Resource.SharedAcrossContainers` only after both pass.
5. **Active membership only:** `Archived`/dismissed `CourseAsset` rows do **not** satisfy membership checks.
6. **Shared-asset blast radius:** On existing resources with `IsMutating == true` (`Edit`/`Publish`/`Archive`/`Delete`), if the same `ResourceArn` is referenced by active `CourseAsset` rows in more than one course, deny with `409 Resource.SharedAcrossContainers` (forcing unlink via `Courses` pool dismiss or tenant-wide flat editing).
7. **Create/Upload target validation:** When `targetResourceArn` is supplied on Create/Upload, verify it is a valid container ARN (e.g., `courses/course/{id}` — never `lesson/` or `principal/`), matches `callerTenantId`, and exists in the caller's tenant.

### 4. Async event-driven asset pool registration + explicit `POST /courses/{courseId}/pool`
Keep `VideoUploading`, `Documents`, and `Assessments` blind to `Courses`:
- **Videos:** Keep `UploadVideoRequestedEvent` carrying optional validated `TargetResourceArn`. Fix `CreateVideoCourseAsset` to allocate a fresh `Guid.NewGuid()` for `CourseAsset.Id` and enforce idempotency on `(TenantId, CourseId, ResourceArn)` (enabling multi-course reuse per ADR-0020).
- **Documents & Assessments:** Add optional `string? TargetResourceArn` to `UploadDocumentCommand` (propagated on `DocumentUploadInitiatedEvent` alongside `Title`, `FileName`, `ContentType`, `FileSizeBytes`) and `CreateAssessmentCommand` (new `AssessmentCreatedIntegrationEvent`). `Courses` consumes both, ignores non-course ARNs, and creates the `CourseAsset` row idempotently.
- **Asset lifecycle lookups:** Update `MarkCourseAssetAvailable`, `MarkCourseAssetFailed`, and `SyncResourceMetadata` to match all `CourseAsset` rows by `(TenantId, ResourceArn)` instead of assuming `CourseAsset.Id == ExternalResourceId`.
- **Explicit registration / reuse:** Add `POST /courses/{courseId}/pool` (`courses:Edit` on `ForCourse(tid, courseId)`) to register an existing tenant Video, Document, or Assessment into `{courseId}`'s pool without re-uploading, backed by tenant-verified lookups: hardened `GetVideoMetadataRequest` (accept/verify `TenantId`), existing `DocumentExistsQuery`, and a new tenant-scoped `AssessmentExistsQuery`/metadata request.

### 5. Authoring policy matrix & Identity onboarding
- **Seeded `ManagedPolicies.json` updates:**
  - `CourseWorkerAccess`: add `video:Stream`.
  - `TeacherAccess`: add `video:Stream`, `video:Upload`, and `documents:Upload`.
  - `TenantAdminAccess`: unchanged (remains without `video:Stream`).
- **Managed policy discovery & safety:**
  - Add `GET /identity/policies/managed` guarded by `AccessControlAny` (`identity:ManagePrincipals` on `ForTenant(tid)` OR `identity:ManagePolicies` on `AppUrn`), returning `TenantAssignable` policies only for tenant-scoped callers (all policies for platform callers).
  - Update `CreateManagedPolicy` to accept explicit `Classification` and reject `Platform`-scoped actions inside `TenantAssignable` policies.
- **Atomic one-step `POST /identity/principals`:**
  - Reject `PrincipalType.User` with `PrincipalScope == null` (prevents creating un-loginable managed principals).
  - Accept optional `managedPolicyIds[]` and AWS-style `inlinePolicies[]` (`name` + `statements[]`).
  - Validate every managed policy (existence + classification) and every inline statement against `ManagePrincipalsPermissionEvaluator` **before** persisting, then save the principal and all policy attachments atomically in a single DB transaction. Existing two-step attach endpoints remain supported.

## Consequences

- Zero duplicated authoring CRUD endpoints across `Courses` or future container modules.
- Amending `ResourceArn` paths touches existing ARN unit/integration tests and ADR-0017 D2.1 expectations, which is safe prior to production deployment (ADR-0002).
- `PolicyEvaluationEngine` introduces a distinct `Access.ExplicitDeny` error code (mapped to HTTP `403` just like `Access.Denied`) so contextual fallback never weakens explicit denies.
