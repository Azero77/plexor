# Documents Module HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Documents/Presentation/**` (5 endpoints).
`DocumentsModule.cs` wires persistence, MassTransit saga/outbox, and consumers; it does not map or conditionally enable HTTP routes. All endpoints are registered unconditionally (**no feature flag/conditional mapping**) and **none is anonymous**.

Authorization is declared via `AccessControl(permission, resourceArnResolver)`:
- `api/documents...` routes are Minimal API endpoints with a `documents:*` permission on `ResourceArn.ForTenant(tenantId)` or `ResourceArn.ForDocument(tenantId, id)`.
- `/documents/{DocumentId}/download-url` is a FastEndpoints endpoint with `content:read` on `ResourceArn.ForDocument(tenantId, DocumentId)`.
- The FastEndpoints global `IAMPreprocessor` evaluates the permission (bypassed when `Testing:BypassIAM=true` via `IAMDevPreprocessor`). All handlers rely on an active tenant from `ITenantProvider`; missing tenant returns `401` (`Tenant.NotFound`).

Error conventions: Minimal API endpoints return the unified error body `{ status, title, errors: [{ code, description, type, metadata }] }` via `ToMinimalResult()`; FastEndpoints returns the same unified body via `SendErrorResponseAsync`, with `ProblemDetails` for framework binding/validation errors. Validation failures → `400`; unauthenticated / missing tenant → `401`; forbidden/missing permission → `403`; missing document → `404`.

## Quick Reference

| Method | Route | Auth (permission / scope) | Purpose |
|---|---|---|---|
| POST | `/api/documents/upload` | `documents:Upload` / tenant | Initialize upload and get S3 pre-signed upload URL |
| GET | `/api/documents` | `documents:View` / tenant | List documents (optional file-type filter) |
| GET | `/api/documents/{id:guid}` | `documents:View` / document | Get document details/metadata |
| DELETE | `/api/documents/{id:guid}` | `documents:Delete` / document | Soft-delete a document |
| GET | `/documents/{DocumentId}/download-url` | `content:read` / document | Get CDN or pre-signed download URL for a variant |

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
- **Auth:** `documents:View` on `ResourceArn.ForTenant(tenantId)`.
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
    "createdOn": "datetime"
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
    "metadata": { "key": "value" }
  }
  ```
- **Errors:** `400` empty `id`; `404` `Document.NotFound`; `401` unauthenticated; `403` missing permission.

### GET `/documents/{DocumentId}/download-url`
- **Endpoint:** `src/alphazero-api/Modules/Documents/Presentation/Endpoints/GetDocumentDownloadUrl.cs` (`GetDocumentDownloadUrlEndpoint`, FastEndpoints; tag `Documents`).
- **Purpose:** Resolves a variant download URL. Public documents return `{DocumentPublicCdnDomain}/{variantKey}` directly; private documents return a pre-signed download URL (1-hour expiry, filename `{Title}-{VariantName}.webp`).
- **Auth:** `content:read` on `ResourceArn.ForDocument(tenantId, DocumentId)`.
- **Request:** route `DocumentId: Guid` (non-empty); query `VariantName: string?` (passed as `""` when null).
- **Response:** `200 OK`, `GetDocumentDownloadUrlResponse`:
  ```json
  { "url": "string" }
  ```
- **Errors:** `400` validation (`Document.Variants` when requested variant missing, `Document.Metadata` when document has no `Variants` metadata / unsupported); `401` `Tenant.NotFound` / unauthenticated; `403` missing permission; `404` `Document.NotFound` (not found for tenant) or `Document.Domain.NotFound` (private CDN domain not configured).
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
- `StudentAccess`, `TeacherAccess`: `documents:View`, `content:read`.
- `TenantAdminAccess`: `documents:View` only (no `content:read`).
- `CourseWorkerAccess`: `documents:Upload`, `documents:View`, `content:read`.
- `TenantCourseManagerAccess`: `documents:*`, `content:read`.
- `SuperAdminAccess`: `*`.
