# Documents Module HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Documents/Presentation/**` (5 endpoints).
`DocumentsModule.cs` wires persistence, MassTransit saga/outbox, and consumers; it does not map or conditionally enable HTTP routes. All endpoints are registered unconditionally (**no feature flag/conditional mapping**). `GET /documents/{DocumentId}/download-url` allows anonymous access **only** when `document.IsPublic == true`; all other endpoints require authentication.

Authorization:
- `api/documents...` routes are Minimal API endpoints with `AccessControl(permission, resourceArnResolver)` enforced by `MinimalApiAccessControlFilter` (bypassed only in Development/Testing when `Testing:BypassIAM=true`). All handlers rely on an active tenant from `ITenantProvider`; missing tenant returns `401` (`Tenant.NotFound`).
- **Contextual authorization (ADR-0022):** Course-scoped principals may supply `targetResourceArn` on `POST /api/documents/upload` and header `X-Context-Resource-Arn` on single-resource endpoints (`GET /api/documents/{id}`, `DELETE /api/documents/{id}`, and private `GET /documents/{DocumentId}/download-url`). Fallback runs only after an **implicit** deny (never after explicit `Deny`), rejects cross-tenant ARNs with `403`, and returns `409 Resource.SharedAcrossContainers` on `DELETE` when the document is active in more than one course. Flat `GET /api/documents` stays tenant-wide only.
- `GET /documents/{DocumentId}/download-url` is a FastEndpoints endpoint configured with `AllowAnonymous()` that authorizes inside the handler:
  - `IsPublic == true`: anonymous access allowed (tenant optional, resolved from the document).
  - `IsPublic == false`: requires an authenticated caller with active tenant matching `document.TenantId`, holding staff permission (`documents:View` on `ResourceArn.ForDocument(tenantId, DocumentId)`). Documents is decoupled from course enrollments; enrolled learners access private course documents exclusively via Courses `GET /learn/courses/{CourseId}/resources/{ResourceId}` (ADR-0020).

Error conventions: Minimal API endpoints return the unified error body `{ status, title, errors: [{ code, description, type, metadata }] }` via `ToMinimalResult()`; FastEndpoints returns the same unified body via `SendErrorResponseAsync`, with `ProblemDetails` for framework binding/validation errors. Validation failures → `400`; unauthenticated / missing tenant → `401`; forbidden/missing permission → `403`; missing document → `404`.

## Quick Reference

| Method | Route | Auth (permission / scope) | Purpose |
|---|---|---|---|
| POST | `/api/documents/upload` | `documents:Upload` / tenant | Initialize upload and get S3 pre-signed upload URL |
| GET | `/api/documents` | `documents:View` / tenant (staff-only) | List documents (optional file-type filter) |
| GET | `/api/documents/{id:guid}` | `documents:View` / document | Get document details/metadata |
| DELETE | `/api/documents/{id:guid}` | `documents:Delete` / document | Soft-delete a document |
| GET | `/documents/{DocumentId}/download-url` | Public (`IsPublic=true`) or staff (`documents:View` on document) | Get CDN or pre-signed download URL (decoupled from enrollments; learners use `/learn`) |

## Scope Boundaries (ADR-0016)
- **Batch upload deferred (D0.4):** There is no `/api/documents/upload/batch` endpoint in MVP. Clients upload multiple files by calling single-file `POST /api/documents/upload` per file.
- **Per-document editorial review deferred (D0.8):** Review workflow is course-level only; documents do not carry an editorial `ReviewStatus`.

---

## Upload

### POST `/api/documents/upload`
- **Endpoint:** `src/alphazero-api/Modules/Documents/Presentation/Endpoints/UploadDocument.cs` (`UploadDocument.Endpoint`, Minimal API).
- **Purpose:** Creates a `Document` in `Pending` status, generates an S3 pre-signed upload URL (30-minute expiry) for the private or public input bucket, and publishes `DocumentUploadInitiatedEvent`.
- **Auth:** `documents:Upload` on `ResourceArn.ForTenant(tenantId)`. Requires authenticated user with active tenant.
- **Request body (`UploadDocument.Request`):**
  - `Title: string` — required, non-empty, max 256.
  - `Description: string?` — optional.
  - `FileName: string` — required, non-empty, max 256; extension (default `bin`) becomes `FileType`; S3 key is `documents/{tenantId}/{documentId}/{fileName}`.
  - `ContentType: string` — required, non-empty, max 100.
  - `FileSizeBytes: long` — required, `> 0` and `<= 5 GiB` (5,368,709,120 bytes).
  - `ProfileType: string?` — optional; stored in `Metadata["ProcessingProfile"]` and used as profile metadata.
  - `IsPublic: bool = false` — selects public vs private input storage.
  - `TargetResourceArn: string? = null` — optional container ARN (e.g., `az:course:{tenantId}:courses/course/{courseId}`) for contextual `documents:Upload` authorization and automatic pool registration on `DocumentUploadInitiatedEvent` (ADR-0022).
- **Response:** `200 OK`, `UploadDocument.Response`:
  ```json
  {
    "documentId": "guid",
    "arn": "string",
    "uploadPresignedUrl": "string",
    "s3Key": "string",
    "headers": { "content-type": "...", "x-amz-meta-...": "..." }
  }
  ```
- **Errors:** `400` validation (`Title`/`FileName`/`ContentType` required or too long, `FileSizeBytes` out of range, `Document.Create` validation); `401` `Tenant.NotFound` / unauthenticated; `403` missing permission.

---

## List & Read

### GET `/api/documents`
- **Endpoint:** `src/alphazero-api/Modules/Documents/Presentation/Endpoints/ListDocuments.cs` (`ListDocuments.Endpoint`, Minimal API).
- **Purpose:** Lists tenant documents for the Asset Library, ordered by `CreatedOn` descending.
- **Auth:** **Staff-only** — `documents:View` on `ResourceArn.ForTenant(tenantId)`. (`StudentAccess` does not hold `documents:View`; Students receive `403`.)
- **Request query:** `type: string?` — optional file-type filter. Normalized to lower-case with leading `.` trimmed (e.g. `pdf`, `.JPG`); blank ignored.
- **Response:** `200 OK`, `List<DocumentSummaryResponse>`:
  ```json
  [{
    "id": "guid",
    "arn": "string",
    "title": "string",
    "description": "string|null",
    "fileType": "string",
    "fileSizeBytes": 0,
    "createdOn": "datetime",
    "type": "Unknown|Image|Video|Audio|Pdf|Document",
    "status": "Pending|Processing|Ready|Faulted",
    "isPublic": false,
    "publicUrl": "string|null"
  }]
  ```
- **Errors:** `401` `Tenant.NotFound` / unauthenticated; `403` missing permission; no declared `400` (unknown type simply yields empty list).

### GET `/api/documents/{id:guid}`
- **Endpoint:** `src/alphazero-api/Modules/Documents/Presentation/Endpoints/GetDocument.cs` (`GetDocument.Endpoint`, Minimal API).
- **Purpose:** Returns document details, processing status/type, metadata, and ARN.
- **Auth:** `documents:View` on `ResourceArn.ForDocument(tenantId, id)`.
- **Request route:** `id: Guid` — must be non-empty (`GetDocumentQueryValidator`).
- **Response:** `200 OK`, `DocumentDetailsResponse`:
  ```json
  {
    "id": "guid",
    "arn": "string",
    "title": "string",
    "description": "string|null",
    "fileType": "string",
    "fileSizeBytes": 0,
    "createdOn": "datetime",
    "type": "Unknown|Image|Video|Audio|Pdf|Document",
    "status": "Pending|Processing|Ready|Faulted",
    "isPublic": false,
    "publicUrl": "string|null",
    "metadata": { "key": "value" }
  }
  ```
- **Errors:** `400` empty `id`; `404` `Document.NotFound`; `401` unauthenticated; `403` missing permission.

### GET `/documents/{DocumentId}/download-url`
- **Endpoint:** `src/alphazero-api/Modules/Documents/Presentation/Endpoints/GetDocumentDownloadUrl.cs` (`GetDocumentDownloadUrlEndpoint`, FastEndpoints; tag `Documents`).
- **Purpose:** Resolves a CDN or pre-signed download URL for a document. Public documents (`IsPublic == true`) return `{DocumentPublicCdnDomain}/{key}` directly; private documents (`IsPublic == false`) return a pre-signed download URL (1-hour expiry).
- **Auth:**
  - `IsPublic == true`: **anonymous allowed** (tenant optional; resolved from the document).
  - `IsPublic == false`: requires authenticated caller with matching tenant AND **staff permission** (`documents:View` on `ResourceArn.ForDocument(tenantId, DocumentId)`). Decoupled from course enrollments (ADR-0020); enrolled learners receive private course document URLs via `GET /learn/courses/{CourseId}/resources/{ResourceId}` (which calls internal `GetCourseDocumentDeliveryRequest` serving `OutputPrivate` / public CDN delivery with `600s` TTL).
- **Variant fallback & filename:**
  - `VariantName` is optional. When omitted, empty, or `original`, resolves `Metadata["Variants"]["original"]` when present and otherwise falls back to the document's source `S3Key`.
  - Download filename extension and `Content-Type` header override are derived from `doc.FileType` (e.g., `pdf` → `.pdf` / `application/pdf`; never hardcoded to `.webp`).
- **Request:** route `DocumentId: Guid` (non-empty); query `VariantName: string?`.
- **Response:** `200 OK`, `GetDocumentDownloadUrlResponse`:
  ```json
  { "url": "string" }
  ```
- **Errors:** `400` validation (`Document.Variants` when requested non-original variant is missing, `Document.Metadata` when document has no `Variants` metadata for a non-original variant, `Document.S3Key` when source key is empty); `401` `Tenant.NotFound` / unauthenticated (private docs); `403` missing staff permission and no active enrollment (private docs); `404` `Document.NotFound` (missing or cross-tenant private doc) or `Document.Domain.NotFound` (CDN domain not configured).
- **Note:** Route has **no `api/` prefix** (FastEndpoints `Get("/documents/{DocumentId}/download-url")` with no route prefix configured).

---

## Delete

### DELETE `/api/documents/{id:guid}`
- **Endpoint:** `src/alphazero-api/Modules/Documents/Presentation/Endpoints/DeleteDocument.cs` (`DeleteDocument.Endpoint`, Minimal API).
- **Purpose:** Soft-deletes a document (`MarkAsDeleted`, sets `IsDeleted=true` and `OnDeleted` timestamp).
- **Auth:** `documents:Delete` on `ResourceArn.ForDocument(tenantId, id)`.
- **Request route:** `id: Guid` — must be non-empty (`DeleteDocumentCommandValidator`).
- **Response:** `204 No Content` (empty body).
- **Errors:** `400` empty `id`; `404` `Document.NotFound`; `401` unauthenticated; `403` missing permission.

---

## Pre-defined Permission Grants (reference)

From `Modules/Identity/Domain/SeedData/ManagedPolicies.json`:
- `StudentAccess`: no `documents:View` and no `content:read` (students access public docs anonymously and private docs via active course enrollment only).
- `TeacherAccess`: `documents:Upload`, `documents:View`, `content:read` (ADR-0022).
- `TenantAdminAccess`: `documents:View`, `content:read`.
- `CourseWorkerAccess`: `documents:Upload`, `documents:View`, `content:read`.
- `TenantCourseManagerAccess`: `documents:*`, `content:read`.
- `SuperAdminAccess`: `*`.
