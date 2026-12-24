# System Roles & Managed Policies

AlphaZero comes with pre-defined **Principal Templates** (Roles) and **Managed Policies** aligned with PRD §4 to handle common authorization scenarios.

Live seed sources:

- `src/alphazero-api/Modules/Identity/Domain/SeedData/PrincipalTemplates.json`
- `src/alphazero-api/Modules/Identity/Domain/SeedData/ManagedPolicies.json`

All 11 `PrincipalType.Role` templates and their 11 managed policies are seeded idempotently in every environment. The `SuperAdmin` entry (`00000000-0000-0000-0000-000000000003`) is a **dev-only** `PrincipalType.User` (not a role template) paired with `SuperAdminAccess` (`00000000-0000-0000-0000-000000000005`).

> **Note (ADR-0007):** The legacy shared student template GUID `...100000000002` was retired by [ADR-0007](../../adr/0007-plan-references-an-independent-principal.md). Course plans now reference an independently created principal chosen at plan creation time.

---

## Core System Roles (PRD §4)

| Role Name | Template GUID | Managed Policy | Policy GUID | Purpose |
| :--- | :--- | :--- | :--- | :--- |
| **Student** | `00000000-0000-0000-0000-000000000001` | `StudentAccess` | `00000000-0000-0000-0000-000000000003` | Learner; consumes content and takes assessments. |
| **Teacher** | `00000000-0000-0000-0000-000000000002` | `TeacherAccess` | `00000000-0000-0000-0000-000000000004` | Subject expert; reviews/edits courses, writes assessments, and views submissions. |
| **TenantsManager** | `00000000-0000-0000-0000-000000000011` | `TenantsManagerAccess` | `00000000-0000-0000-0000-000000000011` | Global admin; creates/manages academies and academy payment settings. |
| **TenantAdmin** | `00000000-0000-0000-0000-000000000012` | `TenantAdminAccess` | `00000000-0000-0000-0000-000000000012` | School-specific admin; manages principals, subjects, catalog settings, and reports. |
| **TenantCourseManager** | `00000000-0000-0000-0000-000000000013` | `TenantCourseManagerAccess` | `00000000-0000-0000-0000-000000000013` | Final QA; approves, rejects, and publishes courses and manages video/documents/assessments. |
| **CourseWorker** | `00000000-0000-0000-0000-000000000014` | `CourseWorkerAccess` | `00000000-0000-0000-0000-000000000014` | Content producer; uploads videos/documents and drafts courses and assessments. |
| **LibraryManager** | `00000000-0000-0000-0000-000000000015` | `LibraryManagerAccess` | `00000000-0000-0000-0000-000000000015` | Manages physical library connections, code generation, and distribution. |
| **LibraryAccountant** | `00000000-0000-0000-0000-000000000016` | `LibraryAccountantAccess` | `00000000-0000-0000-0000-000000000016` | Audits library financials, sells codes, and attaches courses to retail points. |
| **LibraryWorker** | `00000000-0000-0000-0000-000000000017` | `LibraryWorkerAccess` | `00000000-0000-0000-0000-000000000017` | Retail point-of-sale; generates and sells access codes for customers. |
| **TenantSupport** | `00000000-0000-0000-0000-000000000018` | `TenantSupportAccess` | `00000000-0000-0000-0000-000000000018` | Read-only local school support (`support:*`/`moderation:*` actions TBD). |
| **AppSupport** | `00000000-0000-0000-0000-000000000019` | `AppSupportAccess` | `00000000-0000-0000-0000-000000000019` | Read-only global platform support (`support:*`/`moderation:*` actions TBD). |

### Dev-Only Seeded User

| Name | Principal GUID | Type | Managed Policy | Policy GUID | Notes |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **SuperAdmin** | `00000000-0000-0000-0000-000000000003` | `User` | `SuperAdminAccess` | `00000000-0000-0000-0000-000000000005` | Seeded only in `Development` (`includeDevUsers: true`). Grants `*` (Effect: `true`). |

---

## Default Managed Policies

All statements below have `"Effect": true` (allow).

### `StudentAccess` (`...0003`)
- **Actions**: `courses:View`, `courses:Enroll`, `video:View`, `video:List`, `video:Stream`, `subjects:List`, `subjects:View`, `enrollments:*`, `assessments:Submit`, `documents:View`, `content:read`

### `TeacherAccess` (`...0004`)
- **Statement `AllowCourseReviewAndEdit`**: `courses:View`, `courses:Edit`, `courses:Submit`, `courses:ViewAnalytics`, `subjects:List`, `subjects:View`, `enrollments:List`, `enrollments:View`, `video:List`, `video:View`, `documents:View`, `content:read`
- **Statement `AllowAssessmentManagement`**: `assessments:Create`, `assessments:Edit`, `assessments:ViewSubmissions`

### `SuperAdminAccess` (`...0005`)
- **Actions**: `*`

### `TenantsManagerAccess` (`...0011`)
- **Actions**: `tenants:Manage`, `tenants:View`, `payments:ManageAcademySettings`

### `TenantAdminAccess` (`...0012`)
- **Actions**: `tenants:View`, `identity:ManagePrincipals`, `courses:View`, `courses:ViewAnalytics`, `subjects:*`, `enrollments:List`, `enrollments:View`, `payments:ManageCatalog`, `library:Audit`, `documents:View`

### `TenantCourseManagerAccess` (`...0013`)
- **Actions**: `courses:Create`, `courses:Edit`, `courses:View`, `courses:Submit`, `courses:Approve`, `courses:Reject`, `courses:Publish`, `courses:ViewAnalytics`, `courses.overview:Manage`, `subjects:Create`, `subjects:Edit`, `subjects:List`, `subjects:View`, `video:*`, `assessments:Create`, `assessments:Edit`, `assessments:ViewSubmissions`, `documents:*`, `content:read`

### `CourseWorkerAccess` (`...0014`)
- **Actions**: `courses:Create`, `courses:Edit`, `courses:View`, `courses:Submit`, `courses.overview:Manage`, `subjects:List`, `subjects:View`, `video:Upload`, `video:Edit`, `video:List`, `video:View`, `assessments:Create`, `assessments:Edit`, `documents:Upload`, `documents:View`, `content:read`

### `LibraryManagerAccess` (`...0015`)
- **Actions**: `library:*`, `courses:View`, `subjects:List`, `subjects:View`

### `LibraryAccountantAccess` (`...0016`)
- **Actions**: `library:Audit`, `library:SellCodes`, `library:AttachCourses`

### `LibraryWorkerAccess` (`...0017`)
- **Actions**: `library:SellCodes`, `library:GenerateCodes`

### `TenantSupportAccess` (`...0018`)
- **Actions**: `tenants:View`, `courses:View`, `enrollments:List`, `enrollments:View`, `subjects:List`, `subjects:View`

### `AppSupportAccess` (`...0019`)
- **Actions**: `tenants:View`, `courses:View`, `subjects:List`, `subjects:View`

---

## Policy Action Registry

When defining custom policies, use these standard action strings observed in endpoint `AccessControl(...)` declarations:

| Service | Actions |
| :--- | :--- |
| **Identity** | `identity:ManagePrincipals`, `identity:ManagePolicies` |
| **Courses** | `courses:Create`, `courses:Edit`, `courses:View`, `courses:Enroll`, `courses:Submit`, `courses:Approve`, `courses:Reject`, `courses:Publish`, `courses:ViewAnalytics`, `courses.overview:Manage` |
| **Subjects** | `subjects:Create`, `subjects:Edit`, `subjects:List`, `subjects:View` |
| **Enrollments** | `enrollments:List`, `enrollments:View`, `enrollments:Complete` |
| **Video** | `video:Stream`, `video:Upload`, `video:Delete`, `video:Edit`, `video:List`, `video:View` |
| **Documents** | `documents:Upload`, `documents:View`, `documents:Delete` |
| **Content** | `content:read` |
| **Tenants** | `tenants:Manage`, `tenants:View` |
| **Assessments** | `assessments:Create`, `assessments:Edit`, `assessments:Submit`, `assessments:ViewSubmissions` |
| **Library** | `library:Audit`, `library:GenerateCodes`, `library:SellCodes`, `library:AttachCourses` |
| **Payments** | `payments:ManageAcademySettings`, `payments:ManageCatalog`, `payments:ManageProviders`, `payments:OpenReview`, `payments:ApproveReview`, `payments:AdjustLedger`, `payments:IssueRefund`, `payments:RecordSettlement`, `payments:RunReconciliation` |
| **Support / Moderation** | *TBD* — not yet implemented in endpoint `AccessControl(...)` checks; `TenantSupport` and `AppSupport` currently carry read-only permissions. |

## Resource Type Mapping

The `ResourceType` enum in `AlphaZero.Shared.Authorization` maps `service` segments in ARNs to module boundaries.

- `identity`
- `courses`
- `video`
- `tenant` (singular — concrete ARNs use `az:tenant:global:tenant/{id}`, e.g. `ResourceArn.ForTenant(id)`)
- `library`
- `assessments`
