# VideoUploading Module — Endpoint Reference

Module Presentation layer: `src/alphazero-api/Modules/VideoUploading/Presentation`.

**10 HTTP endpoints** + **1 SignalR hub**:

- **Upload** — request pre-signed S3 upload URL(s) for a video (and optional thumbnail).
- **Playback / Streaming** — create a playback session, fetch streaming metadata, fetch the ClearKey decryption key (one legacy duplicate route).
- **Video Info** — patch title/description (mounted under the debug prefix).
- **Debug** — list / inspect / inspect processing state / delete videos (tagged "Video Uploading Debug", but **not** environment- or feature-gated in code).
- **Hubs** — SignalR progress notifications.

Common notes:
- Routes are mapped with no `/api` group prefix beyond the path shown; casing is as written.
- Minimal API endpoints (`IEndpoint`) and FastEndpoints endpoints are both auto-discovered in this module.
- Permission checks use `AccessControl(action, ARN)` metadata evaluated by the shared IAM pipeline (`video:*` actions on resource ARNs); FastEndpoints endpoints additionally run the global `IAMPreprocessor` (or `IAMDevPreprocessor` when `Testing:BypassIAM=true`), and the pre-request handlers below.
- **Security model (ADR-0017 D2.5, ADR-0022):** `StudentAccess` does **not** hold `video:List` or `video:View`. All `/api/video-uploading/debug/videos*` routes are staff-only operational routes; `TenantAdminAccess` holds read-only `video:List` and `video:View` (cannot upload, edit, or delete). `CourseWorkerAccess` and `TeacherAccess` hold `video:Stream` (and `TeacherAccess` also holds `video:Upload`).
- **Contextual authorization (ADR-0022):** Course-scoped principals may call `POST /api/video-uploading/upload` with a container `targetResourceArn` (e.g., `az:course:{tenantId}:courses/course/{courseId}`), and single-resource endpoints (`GET /api/video-uploading/debug/videos/{id}`, `GET .../state`, `PATCH .../videos/{id}`, `DELETE .../videos/{id}`, `POST /api/videos/{VideoId}/playback-session`, `GET /api/video/{videoId}`, `GET /api/video/keys/{VideoId}`, `GET /api/videos/{videoId}/key`) with header `X-Context-Resource-Arn`. Fallback runs only after an **implicit** deny (never after explicit `Deny`), rejects cross-tenant ARNs with `403`, and returns `409 Resource.SharedAcrossContainers` on mutating calls (`PATCH`/`DELETE`) if the video is active in more than one course. Flat `GET /api/video-uploading/debug/videos` stays tenant-wide only.
- **Deferred MVP scope (ADR-0016):**
  - **D0.1:** Server-side video watch-progress sync, ≥80% watch + quiz-pass completion gate, and lesson drop-off analytics are deferred past MVP. Lesson completion uses Courses' `VARBIT` bitmask (`POST /courses/enrollments/{EnrollmentId}/complete`).
  - **D0.4:** Batch video upload endpoints (`/upload/batch`) are deferred past MVP. Clients upload multiple files by calling single-file `POST /api/video-uploading/upload` per file.
  - **D0.8:** Per-video editorial review status is deferred past MVP; QA review is course-level.
- Most error responses use the shared unified error JSON (`{ status, title, errors: [{ code, description, type, metadata }] }`) even where `ProducesProblem` is declared.
- Request DTO properties in Minimal APIs bind from JSON body (camelCase names per record parameters).

## Quick reference

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/api/video-uploading/upload` | `video:Upload` on tenant ARN | Request pre-signed S3 URL(s) for video upload (+ optional thumbnail) |
| POST | `/api/videos/{VideoId:guid}/playback-session` | Authenticated user with `video:Stream` (ticket checked if supplied) | Issue playback session data (edge capability cookie + watermark context) |
| GET | `/api/video/{videoId:guid}` | Valid playback ticket **or** `video:Stream` on video ARN | Get HLS streaming URL / encryption / license info for a video |
| GET | `/api/video/keys/{VideoId:guid}` | Valid playback ticket **or** `video:Stream` permission | Return binary decryption key for an encrypted video |
| GET | `/api/videos/{videoId:guid}/key` *(deprecated)* | Valid playback ticket **or** `video:Stream` permission | Legacy duplicate of the key route |
| PATCH | `/api/video-uploading/debug/videos/{id:guid}` | `video:Edit` on video ARN | Update video title and description |
| GET | `/api/video-uploading/debug/videos` | `video:List` on tenant ARN | List videos (paged, staff-only) |
| GET | `/api/video-uploading/debug/videos/{id:guid}` | `video:View` on video ARN | Get video details (staff-only) |
| GET | `/api/video-uploading/debug/videos/{id:guid}/state` | `video:View` on video ARN | Get processing/transcoding state (staff-only) |
| DELETE | `/api/video-uploading/debug/videos/{id:guid}` | `video:Delete` on `ForVideo(tenantId, id)` | Delete a video record and emit `VideoDeletedIntegrationEvent` |
| SignalR | `/hubs/video-progress` | Authenticated; `JoinVideoGroup` verifies tenant ownership + `video:View` | Join/leave per-video groups; receive `ProgressUpdated` events |

---

## Upload

### `POST /api/video-uploading/upload`

- **Endpoint class/file:** `Upload.Endpoint` in `src/alphazero-api/Modules/VideoUploading/Presentation/Features/Upload.cs` (Minimal API)
- **Purpose:** Creates a video record in `Processing` status and returns S3 pre-signed upload URL(s)/headers for the source MP4 and an optional thumbnail.
- **Auth/authorization:** `video:Upload` on `ResourceArn.ForTenant(tenantId)` (tenant-scoped `AccessControl`; errors 401/403).
- **Request body (`Upload.Request`):**
  - `fileName: string` — required; non-empty; must end with `.mp4` (case-insensitive)
  - `contentType: string` — required; non-empty; must equal `video/mp4` (case-insensitive)
  - `title: string` — required; non-empty; max length 255
  - `description: string?` — optional (written as metadata, defaults to empty string)
  - `transcodingMethod: string?` — optional; defaults to `FFMPEG`; must be a `VideoTranscodingMetehod` enum name (`FFMPEG` or `MediaConvert`, case-insensitive)
  - `encryptionMethod: string?` — optional; defaults to `None`; must be a `VideoEncryptionMethod` enum name (`None`, `ClearKey`, `DRM`, case-insensitive)
  - `targetResourceArn: string?` — optional; when supplied, must parse via `ResourceArn.TryParse`, match caller `tenantId`, and reference a valid container ARN (e.g., `az:course:{tenantId}:courses/course/{courseId}`). Validated contextually when flat tenant `video:Upload` is implicitly denied. Courses' consumer creates a `Pending` `VideoCourseAsset` in that course's asset pool with a fresh `CourseAsset.Id` (idempotent on `(TenantId, CourseId, ResourceArn)`).
  - `ThumbnailFileName: string?`, `ThumbnailContentType: string?` — optional; thumbnail upload used only when **both** are non-null. Validation when present: content type in `image/jpeg`, `image/jpg`, `image/webp`; filename ends with `.jpg`, `.jpeg`, or `.webp`
- **Response (200 OK, `Upload.Response`):**
  - `videoId: Guid`, `tenantId: Guid`, `key: string`, `preSignedUrl: string`, `transcodingMethod: string`, `encryptionMethod: string`, `headers: Dictionary<string,string>`
  - `thumbnailKey: string?`, `thumbnailPreSignedUrl: string?`, `thumbnailHeaders: Dictionary<string,string>?`
- **Notable errors:** 400 validation failures (including missing tenant `Tenant.NotFound` as an `Error.Failure`, which maps to 400 under unified error mapping); 401 unauthenticated; 403 missing permission.
- **Flags/conditions:** None.

---

## Playback / Streaming

### `POST /api/videos/{VideoId:guid}/playback-session`

- **Endpoint class/file:** `CreatePlaybackSessionEndpoint` in `src/alphazero-api/Modules/VideoUploading/Presentation/Features/CreatePlaybackSession.cs` (FastEndpoints)
- **Purpose:** Validates access to a published video and issues session data: a BFF master-manifest URL, a signed edge-capability cookie for Cloudflare CDN segment delivery, and dynamic watermark identity context.
- **Auth/authorization:** No `AccessControl` metadata on the endpoint. Pre-request handler (`CreatePlaybackSessionPreRequestHandler` → `VideoStreamAuthorization`):
  - If `ticket` supplied: verifies HMAC signature, expiration, and strict binding (`TenantId`, `UserId`, `VideoId`, and device `Fingerprint` when present); returns `403 Ticket.InvalidOrExpired` / `Ticket.VideoMismatch` on mismatch.
  - Otherwise requires authenticated context and evaluates `video:Stream` strictly on `ResourceArn.ForVideo(tenantId, videoId)` (no caller-supplied `ForCourseVideo` grant without a ticket, ADR-0020).
  - Edge capability cookie (`cf_video_token`) TTL is **15 minutes**.
  - The command handler itself also requires a non-null authenticated user context, returning 401 `Identity.Unauthorized` otherwise (so a ticket alone does not produce a session without authenticated identity).
- **Request:** route `VideoId: Guid`; body `CreatePlaybackSessionRequest`:
  - `VideoId: Guid` (from route; must be non-empty)
  - `Ticket: string?` (optional playback ticket)
  - `CourseId: Guid?` (optional; required when `ItemId` is supplied)
  - `ItemId: Guid?` (optional)
- **Response (200 OK, `PlaybackSessionDto`):**
  - `SessionId: Guid`, `VideoId: Guid`, `MasterManifestUrl: string` (`/api/player/{videoId}/master` plus optional `courseId`/`itemId` query params)
  - `EdgeCapability`: `{ CookieName, CookieValue, Domain?, Path, ExpiresAt, HttpOnly, Secure, SameSite }`
  - `WatermarkContext`: `{ UserId, UserName?, UserDeviceid?, userDeviceName?, TenantId, IssuedAt }`
- **Notable errors:** 400 validation (`VideoId` empty, `ItemId` without `CourseId`); 401 `Identity.Unauthorized`; 403 ticket invalid/mismatch or missing `video:Stream`; 404 `Video.NotFound`; 409 `Video.NotReady` (video not `Published`).
- **Flags/conditions:** None.

### `GET /api/video/{videoId:guid}`

- **Endpoint class/file:** `GetStreamingInfo.Endpoint` in `src/alphazero-api/Modules/VideoUploading/Presentation/Features/Streaming/GetStreamingInfo.cs` (Minimal API)
- **Purpose:** Returns the streaming manifest URL and encryption/licensing information for a video.
- **Auth/authorization:** Protected by `GetStreamingInfoPreRequestHandler`:
  - If `ticket` is supplied (query `ticket` or header `X-Playback-Ticket`): verifies the ticket via `IPlaybackTicketSigner` and requires `payload.VideoId == videoId` (`403 Ticket.InvalidOrExpired` / `Ticket.VideoMismatch`).
  - Otherwise requires an authenticated caller (`401 Identity.Unauthorized`) with `video:Stream` on `ResourceArn.ForVideo(tenantId, videoId)` (`403` when denied).
- **Request:** route `videoId: Guid`; optional query `ticket: string?`; optional header `X-Playback-Ticket: string?`.
- **Response (200 OK, `StreamingInfoResponseDTO`):**
  - `url: string` (e.g. `http://{VideoCdnDomain}/{playbackUrl}` or fallback `.../streaming/{videoId}/master.m3u8`)
  - `encryptionMethod: string?` (actual `video.Metadata.EncryptionMethod`, defaulting to `"None"` when unset/empty)
  - `licenseUrl: string?` (`null` when `encryptionMethod` is `"None"`, otherwise `/api/video/keys/{videoId}`)
  - `drm: DrmInfo?` (`widevineUrl?`, `playReadyUrl?`, `token?`; currently null)
- **Notable errors:** 401 `Identity.Unauthorized`; 403 `Ticket.InvalidOrExpired`, `Ticket.VideoMismatch`, or missing `video:Stream`; 404 `Video.NotFound`.
- **Flags/conditions:** Active `IStreamingService` implementation is `DatabaseCloudFlareCdnVideoStreamingService`.

### `GET /api/video/keys/{VideoId:guid}`

- **Endpoint class/file:** `GetVideoKeyEndpoint` in `src/alphazero-api/Modules/VideoUploading/Presentation/Features/GetVideoKey.cs` (FastEndpoints)
- **Purpose:** Returns the binary ClearKey/AES decryption key for HLS playback of an encrypted video.
- **Auth/authorization:** No `AccessControl` metadata. Pre-request handler (`GetVideoKeyPreRequestHandler`):
  - If ticket supplied (query or header): verifies ticket and matching `VideoId`, else 403 `Ticket.InvalidOrExpired` / `Ticket.VideoMismatch`; otherwise
  - Requires authenticated context and `video:Stream` on `ResourceArn.ForVideo(tenantId, videoId)`.
- **Request:** route `VideoId: Guid`; query `Ticket: string?`; header `X-Playback-Ticket: string?`.
- **Response (200 OK):** raw binary stream (`application/octet-stream`) of the hex-decoded stored key (documented as 16-byte AES key).
- **Notable errors:** 400 validation (`VideoId` empty); 401 unauthenticated; 403 invalid ticket/missing `video:Stream`; 404 `VideoSecret.NotFound`; `VideoSecret.InvalidFormat` when stored key is not valid hex (declared as 500 in summary, but as `Error.Failure` it maps to 400 via the unified error mapper).
- **Flags/conditions:** None.

### `GET /api/videos/{videoId:guid}/key` *(deprecated)*

- **Endpoint class/file:** `GetVideoKey.Endpoint` in `src/alphazero-api/Modules/VideoUploading/Presentation/Features/Streaming/GetVideoKey.cs` (FastEndpoints, `[Obsolete("Deprecated. Use GET api/video/keys/{VideoId:guid} ...")]`)
- **Purpose:** Legacy duplicate of the key endpoint; still mapped for backward compatibility.
- **Auth/authorization:** Same pre-request handler behavior as `GetVideoKeyEndpoint` (ticket or `video:Stream` on `ResourceArn.ForVideo(tenantId, videoId)`).
- **Request:** route `videoId: Guid`; query `Ticket: string?`; header `X-Playback-Ticket: string?`.
- **Response (200 OK):** raw binary stream (`application/octet-stream`).
- **Notable errors:** Same error set as `GET /api/video/keys/{VideoId:guid}` (401/403/404, invalid format failure).
- **Flags/conditions:** Deprecated/obsolete; no route-level removal flag — still registered.

---

## Video Info

### `PATCH /api/video-uploading/debug/videos/{id:guid}`

- **Endpoint class/file:** `UpdateVideoInfo.Endpoint` in `src/alphazero-api/Modules/VideoUploading/Presentation/Features/UpdateVideoInfo.cs` (Minimal API, tagged "Video Uploading Debug")
- **Purpose:** Updates a video's `Title` and `Description` metadata.
- **Auth/authorization:** `video:Edit` on `ResourceArn.ForVideo(tenantId, id)` (401/403).
- **Request:** route `id: Guid`; body `UpdateVideoInfo.Request`:
  - `Title: string` — required; rejected by domain if null/whitespace (`Video.EmptyTitle`, 400)
  - `Description: string?`
- **Response (204 No Content):** empty body.
- **Notable errors:** 400 `Video.EmptyTitle`; 401; 403; 404 `Video.NotFound`.
- **Flags/conditions:** Debug route prefix/tag only; not gated by environment or feature flag.

---

## Debug

All four endpoints are Minimal API (`IEndpoint`) classes in `src/alphazero-api/Modules/VideoUploading/Presentation/Features/Debug.cs`, tagged `"Video Uploading Debug"`. They are labeled debug but are registered unconditionally (no environment/feature flag check in source).

### `GET /api/video-uploading/debug/videos`

- **Endpoint class:** `Debug.GetVideosEndpoint`
- **Purpose:** Paged list of videos for the tenant.
- **Auth:** `video:List` on `ResourceArn.ForTenant(tenantId)`.
- **Request:** query `page: int?` (default 1), `perPage: int?` (default 10). No explicit validation.
- **Response (200 OK, `PagedResult<Debug.VideoResponse>`):**
  - `items: VideoResponse[]`, `totalCount: int`, `currentPage: int`, `pageSize: int`, plus computed `totalPages: int`, `hasNextPage: bool`, `hasPreviousPage: bool`
  - `Debug.VideoResponse`: `id: Guid`, `title: string`, `description: string?`, `status: string`, `thumbnailUrl: string?`, `streamingUrl: string?`, `metadata: VideoMetadata`, `specifications: VideoSpecifications`, `sourceKey: string`, `outputFolder: string?`, `createdOn: DateTime`, `publishedOn: DateTime?`
    - `metadata`: `originalFileName`, `contentType`, `fileSize: long`, `transcodingMethod`, `encryptionMethod?`
    - `specifications`: `duration: TimeSpan`, `resolution: { width: int, height: int }`
  - URLs are prefixed with `http://{VideoCdnDomain}` when not already absolute; `streamingUrl` only set when status is `Published` and playback URL exists (appends `/master.m3u8` if needed).
- **Notable errors:** 401, 403.
- **Flags/conditions:** Debug prefix/tag only; unconditional.

### `GET /api/video-uploading/debug/videos/{id:guid}`

- **Endpoint class:** `Debug.GetVideoEndpoint`
- **Purpose:** Returns a single video's details mapped to `Debug.VideoResponse`.
- **Auth:** `video:View` on `ResourceArn.ForVideo(tenantId, id)`.
- **Request:** route `id: Guid`.
- **Response (200 OK):** `Debug.VideoResponse` (shape above).
- **Notable errors:** 401, 403, 404 `Video.NotFound`.
- **Flags/conditions:** Debug prefix/tag only; unconditional.

### `GET /api/video-uploading/debug/videos/{id:guid}/state`

- **Endpoint class:** `Debug.GetVideoStateEndpoint`
- **Purpose:** Returns the video's processing pipeline state (`VideoStateDto`).
- **Auth:** `video:View` on `ResourceArn.ForVideo(tenantId, id)`.
- **Request:** route `id: Guid`.
- **Response (200 OK, `VideoStateDto`):**
  - `videoId: Guid`, `tenantId: Guid`, `stage: PipelineStage` (`Uploaded=1`, `Analyzing=2`, `Preparing=3`, `Transcoding=4`, `Publishing=5`, `Published=6`, `Failed=99`), `mediaConverterJobId: string?`, `version: int`
- **Notable errors:** 401, 403, 404 `VideoState.NotFound`.
- **Flags/conditions:** Debug prefix/tag only; unconditional.

### `DELETE /api/video-uploading/debug/videos/{id:guid}`

- **Endpoint class:** `Debug.DeleteVideoEndpoint`
- **Purpose:** Deletes a video record via `DeleteVideoCommand` (`IVideoRepository.Remove`; returns 204) and publishes `VideoDeletedIntegrationEvent` (`VideoId`, `TenantId`, `SourceKey`, `OutputFolder`) for downstream S3/R2 output cleanup and linked `CourseAsset` cleanup.
- **Auth:** `video:Delete` on `ResourceArn.ForVideo(tenantId, id)` (resolved from tenant context — never `Guid.Empty`). `DeleteVideoCommandHandler` also explicitly verifies `video.TenantId == callerTenantId`, returning `404 Video.NotFound` on cross-tenant access.
- **Request:** route `id: Guid`.
- **Response (204 No Content):** empty body.
- **Notable errors:** 401, 403, 404 `Video.NotFound`.
- **Flags/conditions:** Staff-only operational route; unconditional.

---

## Hubs

### SignalR hub `/hubs/video-progress`

- **Files:**
  - `src/alphazero-api/Modules/VideoUploading/Presentation/Endpoints/VideoProgressHubEndpoint.cs` (`MapHub<VideoProgressHub>("/hubs/video-progress")`)
  - `src/alphazero-api/Modules/VideoUploading/Presentation/Hubs/VideoProgressHub.cs`
  - `src/alphazero-api/Modules/VideoUploading/Presentation/Services/SignalRVideoProgressNotifier.cs`
- **Registration:** `AddSignalR()` and `IVideoProgressNotifier` → `SignalRVideoProgressNotifier` registered globally in `VideoUploadingModule.RegisterGlobal`.
- **Auth/authorization:** Endpoint mapping uses `.RequireAuthorization()` and `VideoProgressHub` is decorated with `[Authorize]`. Inside `JoinVideoGroup(string videoId)`, the hub validates the `videoId` GUID, verifies an authenticated context and tenant context, confirms `video.TenantId == tenantId`, and authorizes `video:View` on `ResourceArn.ForVideo(tenantId, parsedVideoId)` via `IPolicyEvaluatorService` (throwing `HubException` on failure).
- **Client-to-server methods:**
  - `JoinVideoGroup(string videoId)` → adds connection to group `video-{videoId}`
  - `LeaveVideoGroup(string videoId)` → removes connection from group `video-{videoId}`
- **Server-to-client events:**
  - `ProgressUpdated` sent to group `video-{VideoId}` with `VideoProgressNotification { VideoId: string, TenantId: string, Stage: string, Status: string, Metadata: string? }` (emitted from `UpdateVideoProgressCommand`, `SQSVideoPublishedConsumer`, `SQSVideoProcessingFailedConsumer`).
- **Transport paths:** Standard SignalR hub endpoints are served under `/hubs/video-progress` (e.g. negotiate at `/hubs/video-progress/negotiate`).
- **Flags/conditions:** Unconditional.
