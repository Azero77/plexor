# System Roles & Managed Policies

AlphaZero comes with pre-defined **Principal Templates** (Roles) and **Managed Policies** aligned with PRD §4 and ADRs 0016–0018 to handle common authorization scenarios.

Live seed sources:

- `src/alphazero-api/Modules/Identity/Domain/SeedData/PrincipalTemplates.json`
- `src/alphazero-api/Modules/Identity/Domain/SeedData/ManagedPolicies.json`

All 11 `PrincipalType.Role` templates and **12 production managed policies** (11 role policies + `PlatformFinanceAccess`) are seeded idempotently in every environment. The `SuperAdmin` entry (`00000000-0000-0000-0000-000000000003`) is a **dev-only** `PrincipalType.User` (not a role template) paired with `SuperAdminAccess` (`00000000-0000-0000-0000-000000000005`), yielding **13 total managed policies** when `includeDevUsers: true`.

Every managed policy carries an explicit `Classification` (`Platform` vs `TenantAssignable`, ADR-0017 D1.4). Tenant-scoped callers cannot assign `Platform` policies (`403 Forbidden`).

> **Note (ADR-0007):** The legacy shared student template GUID `...100000000002` was retired by [ADR-0007](../../adr/0007-plan-references-an-independent-principal.md). Course plans now reference an independently created principal chosen at plan creation time.

---

## Core System Roles & Managed Policies

| Role Name | Template GUID | Managed Policy | Policy GUID | Classification | Purpose |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Student** | `00000000-0000-0000-0000-000000000001` | `StudentAccess` | `00000000-0000-0000-0000-000000000003` | `TenantAssignable` | Learner baseline; self-service actions only. Course content comes from course-scoped `Course Plan` principals. |
| **Teacher** | `00000000-0000-0000-0000-000000000002` | `TeacherAccess` | `00000000-0000-0000-0000-000000000004` | `TenantAssignable` | Subject expert; reviews/edits courses, publishes/archives assessments, and views submissions. No asset uploads. |
| **TenantsManager** | `00000000-0000-0000-0000-000000000011` | `TenantsManagerAccess` | `00000000-0000-0000-0000-000000000011` | `Platform` | Global admin; creates/lists/manages academies and academy payment settings. |
| **TenantAdmin** | `00000000-0000-0000-0000-000000000012` | `TenantAdminAccess` | `00000000-0000-0000-0000-000000000012` | `TenantAssignable` | School-specific admin; manages principals, subjects, enrollments, catalog settings, media reads, and analytics. |
| **TenantCourseManager** | `00000000-0000-0000-0000-000000000013` | `TenantCourseManagerAccess` | `00000000-0000-0000-0000-000000000013` | `TenantAssignable` | Final QA; approves, rejects, and publishes courses/assessments and manages video/documents/enrollments. |
| **CourseWorker** | `00000000-0000-0000-0000-000000000014` | `CourseWorkerAccess` | `00000000-0000-0000-0000-000000000014` | `TenantAssignable` | Content producer; uploads videos/documents, manages enrollments, and drafts courses/assessments (cannot publish/archive assessments). |
| **LibraryManager** | `00000000-0000-0000-0000-000000000015` | `LibraryManagerAccess` | `00000000-0000-0000-0000-000000000015` | `TenantAssignable` | Manages physical library connections, code generation, inventory distribution/voiding, and sales. |
| **LibraryAccountant** | `00000000-0000-0000-0000-000000000016` | `LibraryAccountantAccess` | `00000000-0000-0000-0000-000000000016` | `TenantAssignable` | Audits library financials and attaches courses to retail points. Cannot sell codes. |
| **LibraryWorker** | `00000000-0000-0000-0000-000000000017` | `LibraryWorkerAccess` | `00000000-0000-0000-0000-000000000017` | `TenantAssignable` | Retail point-of-sale; sells access codes only (no minting or inventory mutation). |
| **TenantSupport** | `00000000-0000-0000-0000-000000000018` | `TenantSupportAccess` | `00000000-0000-0000-0000-000000000018` | `TenantAssignable` | Local school support; subjects, enrollments, and bounded principal management. |
| **AppSupport** | `00000000-0000-0000-0000-000000000019` | `AppSupportAccess` | `00000000-0000-0000-0000-000000000019` | `Platform` | Read-only global platform support (includes `tenants:List`). |
| *(production policy)* | — | `PlatformFinanceAccess` | `00000000-0000-0000-0000-000000000020` | `Platform` | Finance operations (refunds, reviews, settlements, ledger adjustments, reconciliation, platform analytics). Assigned to distinct maker/checker `PrincipalType.User` principals; handlers enforce `maker != checker`. |

### Dev-Only Seeded User

| Name | Principal GUID | Type | Managed Policy | Policy GUID | Classification | Notes |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **SuperAdmin** | `00000000-0000-0000-0000-000000000003` | `User` | `SuperAdminAccess` | `00000000-0000-0000-0000-000000000005` | `Platform` | Seeded only in `Development` (`includeDevUsers: true`). Grants `*` (Effect: `true`). |

---

## Default Managed Policies

All statements below have `"Effect": true` (allow).

### `StudentAccess` (`...0003`, `TenantAssignable`)
- **Actions**: `courses:Enroll`, `assessments:Submit`, `subjects:List`, `subjects:View`

### `TeacherAccess` (`...0004`, `TenantAssignable`)
- **Statement `AllowCourseReviewAndEdit`**: `courses:View`, `courses:Edit`, `courses:Submit`, `courses:ViewAnalytics`, `subjects:List`, `subjects:View`, `enrollments:List`, `enrollments:View`, `video:List`, `video:View`, `documents:View`, `content:read`
- **Statement `AllowAssessmentManagement`**: `assessments:Create`, `assessments:Edit`, `assessments:View`, `assessments:Publish`, `assessments:Archive`, `assessments:ViewSubmissions`

### `SuperAdminAccess` (`...0005`, `Platform`)
- **Actions**: `*`

### `TenantsManagerAccess` (`...0011`, `Platform`)
- **Actions**: `tenants:Manage`, `tenants:View`, `tenants:List`, `payments:ManageAcademySettings`

### `TenantAdminAccess` (`...0012`, `TenantAssignable`)
- **Actions**: `tenants:View`, `identity:ManagePrincipals`, `courses:View`, `courses:ViewAnalytics`, `subjects:*`, `enrollments:List`, `enrollments:View`, `enrollments:Manage`, `enrollments:Complete`, `payments:ManageCatalog`, `payments:ViewAnalytics`, `library:Audit`, `video:List`, `video:View`, `documents:View`, `content:read`

### `TenantCourseManagerAccess` (`...0013`, `TenantAssignable`)
- **Actions**: `courses:Create`, `courses:Edit`, `courses:View`, `courses:Submit`, `courses:Approve`, `courses:Reject`, `courses:Publish`, `courses:ViewAnalytics`, `courses.overview:Manage`, `enrollments:Manage`, `enrollments:Complete`, `subjects:Create`, `subjects:Edit`, `subjects:List`, `subjects:View`, `video:*`, `assessments:Create`, `assessments:Edit`, `assessments:View`, `assessments:Publish`, `assessments:Archive`, `assessments:ViewSubmissions`, `documents:*`, `content:read`

### `CourseWorkerAccess` (`...0014`, `TenantAssignable`)
- **Actions**: `courses:Create`, `courses:Edit`, `courses:View`, `courses:Submit`, `courses.overview:Manage`, `enrollments:Manage`, `enrollments:Complete`, `subjects:List`, `subjects:View`, `video:Upload`, `video:Edit`, `video:List`, `video:View`, `assessments:Create`, `assessments:Edit`, `assessments:View`, `documents:Upload`, `documents:View`, `content:read`

> **Direct `video:Stream` policy decision:** `video:Stream` without a playback ticket is intentionally restricted to `TenantCourseManagerAccess` (`video:*`) and `SuperAdminAccess` (`*`). `TeacherAccess`, `CourseWorkerAccess`, and `TenantAdminAccess` do not receive blanket `video:Stream`; staff with `courses:Edit` or `courses:Approve` preview course videos via short-lived playback tickets issued by `IssuePlaybackTicket` (`AuthorizeAnyAsync`).

### `LibraryManagerAccess` (`...0015`, `TenantAssignable`)
- **Actions**: `library:*`, `courses:View`, `subjects:List`, `subjects:View`

### `LibraryAccountantAccess` (`...0016`, `TenantAssignable`)
- **Actions**: `library:Audit`, `library:AttachCourses`

### `LibraryWorkerAccess` (`...0017`, `TenantAssignable`)
- **Actions**: `library:SellCodes`

### `TenantSupportAccess` (`...0018`, `TenantAssignable`)
- **Actions**: `tenants:View`, `courses:View`, `enrollments:List`, `enrollments:View`, `enrollments:Manage`, `enrollments:Complete`, `subjects:Create`, `subjects:Edit`, `subjects:List`, `subjects:View`, `identity:ManagePrincipals`

### `AppSupportAccess` (`...0019`, `Platform`)
- **Actions**: `tenants:View`, `tenants:List`, `courses:View`, `subjects:List`, `subjects:View`

### `PlatformFinanceAccess` (`...0020`, `Platform`)
- **Actions**: `payments:IssueRefund`, `payments:OpenReview`, `payments:ApproveReview`, `payments:RecordSettlement`, `payments:AdjustLedger`, `payments:RunReconciliation`, `payments:ViewPlatformAnalytics`

---

## Policy Action Registry

See [Permissions.md](../../Permissions.md) for the complete permission list with `Platform` vs `Tenant` scope metadata. The strongly-typed source of truth is `AlphaZero.Shared.Authorization.PermissionRegistry` (verified against all endpoint `AccessControl(...)` declarations by `PermissionRegistryConventionTests`).

## Resource Type Mapping

The `ResourceType` enum in `AlphaZero.Shared.Authorization` maps `service` segments in ARNs to module boundaries.

- `identity`
- `courses`
- `video`
- `tenant` (singular — concrete ARNs use `az:tenant:{tid}:tenant/{tid}`, e.g. `ResourceArn.ForTenant(tid)`)
- `library`
- `assessments`
