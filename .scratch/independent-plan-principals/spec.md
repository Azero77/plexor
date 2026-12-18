# Spec: Independent Plan Principals, Principal Soft Delete, Plan-Scoped Enrollment & Revoke, and Saga Actor-Noun Removal

## Problem Statement
Admins cannot configure a Course Plan with an independently created Identity Principal, because Courses currently mints a deterministic per-(course, plan) principal for windowed plans via Identity and falls back to a hardcoded shared student template (`00000000-0000-0000-0000-100000000002`) for unlimited plans. Meanwhile, `Enrollment` stores no `CoursePlanId`, `RemovePrincipalFromUserCommand` ignores `PrincipalId`, `Principal` cannot be soft-deleted without breaking existing assignments, and internal Courses↔Identity saga messages hardcode the `"Student"` actor noun.

## Solution
- Principals are created and policy-configured in Identity before any Course Plan references them (`POST /identity/principals` + managed policy attach). Identity has zero knowledge of plans.
- Principals support explicit soft deletion (`IsDeleted = true` via `DeletePrincipalCommand` / `DELETE /identity/principals/{PrincipalId}`), without a global query filter, so existing assignments keep authorizing while new assignments and new plan creations reject retired principals.
- Every Course Plan holds an immutable, unique `PrincipalId` (unique index across all rows including removed plans) validated against Identity (`GetPrincipalStatusRequest` / `IPrincipalLookupService`, plus `GET /identity/principals/{PrincipalId}` endpoint). All `EnsureCoursePlanPrincipal` / `CoursePlanPrincipalFacts` / `ICoursePlanPrincipalService` code is deleted.
- `Enrollment` adds a nullable `CoursePlanId` column (unique key remains `(StudentId, CourseId)`), populated on every grant/enroll path.
- Both grant paths (`GrantCourseAccess` and `EnrollInCourse` / redemption saga) pass `plan.PrincipalId` unconditionally for windowed and null-window plans; the shared template GUID `...100000000002` is retired from `src/`.
- Revocation carries `CoursePlanId` from `Enrollment`, looks up the plan including soft-removed plans (`CatalogPlans`), reads `plan.PrincipalId`, and removes only the exact `(TenantUserId, ResourceArn, PrincipalId)` assignment (no-op for pre-plan rows without `CoursePlanId`).
- Internal Courses↔Identity saga commands, events, consumers, and logs drop the `"Student"` noun via a hard rename.
- Pre-approved documentation amendments (`plans/payments/design.md:476`, `docs/specs/enrollment-lifecycle-and-access-tickets.md:24`, `docs/Identity/how-to/integrate-in-module.md:52`) and tests are updated.

## Implementation Decisions & Contracts
1. **Identity Principal Soft Delete (ADR 0008)**:
   - `Principal` gains `bool IsDeleted` and `MarkDeleted()` (idempotent). `PrincipalDataModel` gains `bool IsDeleted` (mapped in `PrincipalConfiguration` with default `false`, NO `ISoftDeletable`, NO global query filter).
   - `PrincipalRepository` maps `IsDeleted` in `MapToDomain`, `MapToDataModel`, and `Update`.
   - `CachedPrincipal` / `CachedAssignmentMapper` preserves `IsDeleted` on round-trip.
   - `DeletePrincipalCommand(Guid PrincipalId)` + `DELETE /identity/principals/{PrincipalId}` (`identity:ManagePrincipals`) loads principal by id, verifies tenant ownership (not global/foreign tenant if tenant-scoped, or standard tenant check), calls `MarkDeleted()`, updates repository.
   - `AssignPrincipalToUserCommandHandler` rejects `principal.IsDeleted` with `Error.Validation("Principal.Deleted", ...)` (or `Conflict`). Existing assignments and `GetById` / `TenantUserPrincipalAssignmentRepository` continue returning and evaluating retired principals.
2. **Identity Principal Lookup Contract (ADR 0007 + approved stop-gate)**:
   - `Identity.IntegrationEvents`: `GetPrincipalStatusRequest(Guid PrincipalId, Guid TenantId)` and `PrincipalStatusResponse(Guid PrincipalId, bool Exists, bool IsDeleted, Guid TenantId)`.
   - `GetPrincipalStatusRequestHandler` in Identity Infrastructure queries via `IIdentityModule` (`GetPrincipalByIdQuery`), returning existence/deleted/tenant status.
   - `GET /identity/principals/{PrincipalId}` (`GetPrincipalByIdEndpoint` + `GetPrincipalByIdQuery`) returns `PrincipalDetailsDto` (404 when missing).
   - `Courses.Application.Services.IPrincipalLookupService` + `Courses.Infrastructure.RequestResponseMessaging.PrincipalLookupService` wraps `IRequestClient<GetPrincipalStatusRequest>`.
3. **Plan References Independent Principal (ADR 0007)**:
   - Delete `CoursePlanPrincipalFacts`, `EnsureCoursePlanPrincipalCommand`/`Handler`/`Validator`, `EnsureCoursePlanPrincipalRequestHandler`, `EnsureCoursePlanPrincipalMessages`, `ICoursePlanPrincipalService`, `CoursePlanPrincipalService`, and remove DI + callers in `AddPlan`, `UpdatePlan`, `GrantCourseAccess`, `ProvisionAccessCode`.
   - `CoursePlan.Create` and `Course.AddPlan` reject `Guid.Empty` for `PrincipalId` (`Error.Validation("Course.PlanPrincipalId", ...)`).
   - `CoursePlan` has unique index on `PrincipalId` across ALL rows (no `IsRemoved = FALSE` filter).
   - `AddPlanCommand(Guid CourseId, string Name, Guid PrincipalId, int? AccessWindowDays = null)` requires non-empty `PrincipalId` for ALL plans (windowed and null-window), checks existence/not-deleted/tenant-match (`principal.TenantId == course.TenantId || principal.TenantId == Guid.Empty`) via `IPrincipalLookupService`, and rejects duplicate `PrincipalId` cleanly before or via DB unique index + domain check.
   - `UpdatePlanCommand(Guid CourseId, Guid PlanId, string Name, int? AccessWindowDays = null)` and `UpdatePlanRequest` drop `PrincipalId`; `CoursePlan.Update(string name, int? accessWindowDays = null)` and `Course.UpdatePlan` no longer accept or mutate `PrincipalId`.
4. **Enrollment `CoursePlanId` & Unified Grant Path (ADR 0002 + ADR 0007)**:
   - `Enrollment` adds `public Guid? CoursePlanId { get; private set; }`, configured as nullable `uuid` in `EnrollmentConfiguration` + EF migration. `(StudentId, CourseId)` unique index stays unchanged; `PrincipalId` is never stored on `Enrollment`.
   - `EnrollInCourseCommand` accepts `Guid? CoursePlanId = null`, resolves `singlePlan` on self-serve when `CoursePlanId` is null (or looks up explicit `CoursePlanId` when provided), sets `CoursePlanId`, and passes `plan.PrincipalId` unconditionally (no `AccessWindowDays is not null` guard) onto `EnrollmentCreatedDomainEvent` -> `EnrollmentCreatedIntegrationEvent`.
   - `GrantCourseAccessProcessor` sets `CoursePlanId = selectedPlan.Id`, passes `selectedPlan.PrincipalId` unconditionally, removes `EnsurePlanPrincipalAsync`.
   - `EnrollFromSagaConsumer` passes `plan.Id` and `plan.PrincipalId` unconditionally to `EnrollInCourseCommand` and publishes `plan.PrincipalId` in `EnrolledFromSagaEvent`.
   - `EnrollmentCreatedIntegrationEventConsumer` requires non-empty `CoursePlanPrincipalId`; template `...100000000002` is deleted.
5. **Assignment-Scoped Revoke & Plan-Aware Principal Lookup (ADR 0002 + ADR 0005 + ADR 0007)**:
   - `ITenantUserPrincipalAssignmentRepository` + `TenantUserPrincipalAssignmentRepository` + `CachingTenantUserPrincipalAssignmentRepository`: add `GetActiveAssignmentForPrincipal(Guid tenantUserId, string resourceArn, Guid principalId, CancellationToken ct = default)` (or overload / tracked query by `(TenantUserId, PrincipalId)` + exact/contained ARN match). `RemovePrincipalFromUserCommandHandler` uses exact `(TenantUserId, ResourceArn, PrincipalId)` lookup and removes only that assignment.
   - `DeactivateEnrollmentCommandHandler` / `EnrollmentStatusTransitionService` or `RevokeEnrollmentFromSagaConsumer`: on revoke, look up `Enrollment` -> read `enrollment.CoursePlanId`. If `CoursePlanId` is null, publish `EnrollmentRevokedFromSagaEvent(CorrelationId, PrincipalId: null)` -> saga completes with no role removal (pre-plan no-op). If `CoursePlanId` has a value, load course via `WithPlans()` and search `course.CatalogPlans` (includes soft-removed plans!) for `p.Id == enrollment.CoursePlanId.Value` to get `plan.PrincipalId`, carry it in `EnrollmentRevokedFromSagaEvent` -> `CourseRevocationSaga` sends `RemoveRoleFromSagaCommand(CorrelationId, UserId, Resource, PrincipalId)` -> `RemoveRoleFromSagaConsumer` sends `RemovePrincipalFromUserCommand(UserId, PrincipalId, Course.ToString())` (or skips if `PrincipalId == null`/`Guid.Empty`).
6. **Saga Hard Rename (ADR 0004)**:
   - Rename `CourseRedemptionSagaMessages` records, consumers, saga event properties, and logs to drop `"Student"`:
     - `EnrollFromSagaCommand`, `AssignRoleFromSagaCommand`, `EnrolledFromSagaEvent`, `RoleAssignedFromSagaEvent`, `EnrollmentFailedEvent`, `RoleAssignmentFailedEvent`
     - `RevokeEnrollmentFromSagaCommand`, `RemoveRoleFromSagaCommand`, `EnrollmentRevokedFromSagaEvent`, `RoleRemovedFromSagaEvent`, `EnrollmentRevocationFailedEvent`, `RoleRemovalFailedEvent`
     - `EnrollFromSagaConsumer`, `AssignRoleFromSagaConsumer`, `RemoveRoleFromSagaConsumer`, `RevokeEnrollmentFromSagaConsumer`
7. **Doc Amendments (ADR 0007)**:
   - `plans/payments/design.md:476`, `docs/specs/enrollment-lifecycle-and-access-tickets.md:24`, `docs/Identity/how-to/integrate-in-module.md:52`.

## Testing Seams
- Domain unit tests: `Principal`, `Course`, `CoursePlan`, `Enrollment`
- Application handler unit tests: `DeletePrincipal`, `AssignPrincipalToUser`, `RemovePrincipalFromUser`, `GetPrincipalById`, `AddPlan`, `UpdatePlan`, `GrantCourseAccess`, `ProvisionAccessCode`, `EnrollInCourse`, `DeactivateEnrollment`
- Repository/Authorization unit/in-memory EF tests: `PrincipalRepository`, `TenantUserPrincipalAssignmentRepository`, `PolicyEvaluatorService` (for retired principal still authorizing)
- Consumer & Saga unit tests (MassTransit test harness + mocks): `CourseRedemptionSaga`, `CourseRevocationSaga`, `EnrollFromSagaConsumer`, `RevokeEnrollmentFromSagaConsumer`, `AssignRoleFromSagaConsumer`, `RemoveRoleFromSagaConsumer`, `EnrollmentCreatedIntegrationEventConsumer`, `GetPrincipalStatusRequestHandler`
- Migration & DB tests: inspect generated EF Core migrations & `CoursesMigrationTests.cs` (note: Docker is not available in this environment for Testcontainers, which will be flagged honestly in the final report).
