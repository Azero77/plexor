# 🔑 AlphaZero Permission Reference

This document defines the standard permission strings used across the AlphaZero platform.
The code source of truth is `AlphaZero.Shared.Authorization.PermissionRegistry` (`src/alphazero-api/AlphaZero.Shared/Authorization/Permissions.cs`).

## Standard Format
`{service}:{action}` (e.g., `courses:Create`)

## Canonical Resource ARN Grammar (ADR-0017 D2.1, amended by ADR-0022)
Every permission check evaluates against a concrete 4-segment `ResourceArn` (`az:{service}:{tenantId}:{resourcePath}`) matched by strict 4-segment `ResourcePattern` scopes (`ResourcePattern.All` = `az:*:*:*`). Every `ResourcePath` is prefixed with its owning **plural module key** so `arn.ResourcePath.Split('/')[0]` identifies the owning module for contextual authorization routing (`queue:auth-{moduleKey}`):
- **`global`** is the sole outside-tenant `{tenantId}` sentinel; `Guid.Empty` is rejected.
- **Platform root (`ResourceArn.AppUrn`):** `az:platform:global:platform/root`.
- **Academy root (`ResourceArn.ForTenant(tid)`):** `az:tenant:{tid}:tenants/tenant/{tid}`.
- **Platform tenant collection root (`ResourceArn.ForServiceRoot("tenant")`):** `az:tenant:global:root`.
- **Cross-tenant user (`ResourceArn.ForUser(uid)`):** `az:user:global:identity/user/{uid}`.
- **Service collection root (`ResourceArn.ForServiceRoot(service, tid)`):** `az:{service}:{tid}:root` (or `az:{service}:global:root` when `tenantId` is `null`).
- **Module-prefixed resource paths:**

| Module key | Examples |
| :--- | :--- |
| `courses` | `courses/course/{id}`, `courses/course/{cid}/section/{sid}`, `courses/course/{cid}/section/{sid}/lesson/{lid}`, `courses/course/{cid}/video/{vid}`, `courses/course/{cid}/section/{sid}/assessment/{aid}`, `courses/subject/{id}`, `courses/enrollment/{id}` |
| `videos` | `videos/video/{id}` |
| `documents` | `documents/document/{id}` |
| `assessments` | `assessments/assessment/{id}`, `assessments/submission/{id}` |
| `libraries` | `libraries/library/{id}`, `libraries/batch/{batchId}/code/{codeId}` (or `libraries/code/{id}`) |
| `identity` | `identity/principal/{id}`, `identity/policy/{id}`, `identity/user/{id}` |
| `tenants` | `tenants/tenant/{id}` |
| `platform` | `platform/root` |

- **Exact entity service segments:** Nested resources retain distinct service names (`section`, `lesson`, `coursevideo`, `submission`). Subtree scopes spanning child entities use `az:*:{tid}:courses/course/{courseId}/*`; non-`*` service segments are strictly enforced so `az:course:{tid}:*` cannot match unrelated services.
- **Contextual authorization (`X-Context-Resource-Arn` / `targetResourceArn`):** Course-scoped authoring principals call flat `VideoUploading`, `Documents`, and `Assessments` endpoints with an untrusted container hint (`targetResourceArn` on create/upload; `X-Context-Resource-Arn` on single-resource operations). Contextual fallback runs only after an **implicit** deny (never after an explicit `Deny`, `Access.ExplicitDeny`), requires caller permission on the container **and** active asset membership, rejects cross-tenant ARNs with `403`, and returns `409 Resource.SharedAcrossContainers` on mutating operations when the asset is active in more than one course.

---

## 📂 Courses Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `courses:Create` | Tenant | Initialize a new course in Draft status. |
| `courses:View` | Tenant | View course structure and content. |
| `courses:Edit` | Tenant | Add/reorder sections, lessons, and quizzes; rename/archive/soft-delete courses and sections. |
| `courses:Submit` | Tenant | Submit a course for QA review. |
| `courses:Approve` | Tenant | Perform final QA and mark as Approved. |
| `courses:Reject` | Tenant | Send course back to worker with feedback. |
| `courses:Publish` | Tenant | Make course visible to all students in the tenant. |
| `courses:Enroll` | Tenant | Join a course via code or payment. |
| `courses:ViewAnalytics` | Tenant | View course and tenant course analytics. |
| `courses.overview:Manage` | Tenant | Manage course overview metadata. |

## 📋 Enrollments
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `enrollments:List` | Tenant | List enrollments for support/admin tooling. |
| `enrollments:View` | Tenant | View enrollment details and audit logs. |
| `enrollments:Complete` | Tenant | Mark curriculum items complete for an enrollment. |
| `enrollments:Manage` | Tenant | Suspend, reactivate, or deactivate enrollments (ADR-0018 D3.2). |

## 🎥 Video Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `video:Upload` | Tenant | Upload raw MP4s to S3. |
| `video:Stream` | Tenant | Access HLS/Dash streaming segments. |
| `video:Edit` | Tenant | Update video title or metadata. |
| `video:Delete` | Tenant | Permanently remove video assets. |
| `video:List` | Tenant | List videos in the tenant (staff-only; removed from `StudentAccess`, ADR-0017 D2.5). |
| `video:View` | Tenant | View video details and processing state (staff-only; removed from `StudentAccess`, ADR-0017 D2.5). |

## 📄 Documents & Content Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `documents:Upload` | Tenant | Upload documents to storage. |
| `documents:View` | Tenant | List and view documents (staff-only; removed from `StudentAccess`, ADR-0017 D2.6). |
| `documents:Delete` | Tenant | Delete document assets. |
| `content:read` | Tenant | Read protected private document/content assets. |

## 📑 Subjects Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `subjects:Create` | Tenant | Create new grade/subject categories. |
| `subjects:List` | Tenant | List all subjects in the tenant. |
| `subjects:View` | Tenant | View specific subject details. |
| `subjects:Edit` | Tenant | Rename and soft-delete subject categories (refused while referenced by a course). |

## 📝 Assessments Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `assessments:Create` | Tenant | Create draft assessments. |
| `assessments:Edit` | Tenant | Edit draft or published assessments and content. |
| `assessments:View` | Tenant | Staff read access to assessments (ADR-0017 D2.4). |
| `assessments:Publish` | Tenant | Publish an assessment for student submissions (`Teacher` & `TenantCourseManager` only, ADR-0016 D0.10). |
| `assessments:Archive` | Tenant | Archive an assessment (`Teacher` & `TenantCourseManager` only, ADR-0016 D0.10). |
| `assessments:Submit` | Tenant | Start and submit student assessment attempts (ownership-enforced). |
| `assessments:ViewSubmissions` | Tenant | View student assessment submissions. |

## 🛡️ Identity Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `identity:ManagePolicies` | Platform | Create/delete Managed Policies (`ResourceArn.AppUrn`). |
| `identity:ManagePrincipals` | Tenant | Create IAM Principals and attach policies within caller `Principal Scope` (enforced by `ManagePrincipalsPermissionEvaluator`, ADR-0017 D1.4). |
| `identity:AssignRoles` | Tenant | *Deferred / unused in MVP* — `TenantUser` role-assignment HTTP endpoints are not exposed (ADR-0017 D1.2). |

## 🏢 Tenants Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `tenants:Manage` | Platform | Create, update, suspend, activate, or deactivate academies. |
| `tenants:List` | Platform | List academies across the platform (`GET /tenants` on `ResourceArn.AppUrn`, ADR-0017 D1.5). |
| `tenants:View` | Tenant | View academy details (`GET /tenants/{Id}`). |

## 🎟️ Library Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `library:GenerateCodes` | Tenant | Mint access codes for courses (`LibraryManager` only, ADR-0016 D0.11). |
| `library:SellCodes` | Tenant | Search and record physical point-of-sale access code sales. |
| `library:ManageInventory` | Tenant | Distribute or void access codes and batches (`LibraryManager` only, ADR-0018 D3.3). |
| `library:Audit` | Tenant | View financial and inventory logs. |
| `library:AttachCourses` | Tenant | Map courses to specific libraries. |

## 💳 Payments Module
| Permission | Scope | Description |
| :--- | :--- | :--- |
| `payments:ManageCatalog` | Tenant | Create or archive immutable Prices for Products owned by the actor's tenant. |
| `payments:ManageAcademySettings` | Platform | Enable online selling and set Commission Share/refund-window policy for an Academy. |
| `payments:ManageProviders` | Platform | Configure Provider Accounts and currency routes; never exposes secret values. |
| `payments:ViewAnalytics` | Tenant | View one tenant's provider-account/currency analytics and transaction detail. |
| `payments:ViewPlatformAnalytics` | Platform | View all Academies while preserving provider-account/currency partitions. |
| `payments:IssueRefund` | Platform | Decide Refund Requests and issue provider-supported partial/full Refunds. |
| `payments:OpenReview` | Platform (Academy / Platform) | Open an evidence-backed Payment Review Case; does not approve or move money. |
| `payments:ApproveReview` | Platform | Approve/reject a Payment Review Case; the actor must differ from its maker. |
| `payments:RecordSettlement` | Platform | Resolve an approved Settlement case after confirmed transfer evidence. |
| `payments:AdjustLedger` | Platform | Resolve an approved manual-adjustment case through the hardened Ledger posting path. |
| `payments:RunReconciliation` | Platform | Run/re-drive reconciliation and inspect persisted findings. |

Students create Checkout Sessions, view Purchases, and request supported Refunds through ownership and tenant checks rather than staff permissions. Permission checks never replace tenant, Provider Account, currency, environment, capability, or maker/checker validation in Payments commands.
