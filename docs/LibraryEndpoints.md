# Library Module HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Library/Presentation/Endpoints/**` (23 endpoints).
`LibraryModule.cs` wires persistence, outbox, and consumers; it does not add or conditionally map HTTP routes. All endpoints are FastEndpoints classes registered unconditionally; **no endpoint is feature-flagged/conditional** and **none is anonymous**. Every route uses `AccessControl(permission, resourceArn)` and therefore requires authentication plus the listed permission on either the tenant ARN (`ResourceArn.ForTenant(tenantId)`) or a library ARN (`ResourceArn.ForLibrary(tenantId, libraryId)`).

Common status behavior: validation/domain validation failures → `400 ProblemDetails`; unauthenticated or `Tenant.NotFound` → `401`; missing permission / tenant mismatch / forbidden domain errors → `403`; missing resource → `404`; state conflicts → `409`. Error responses use `Microsoft.AspNetCore.Mvc.ProblemDetails`.

## Quick Reference

| Method | Route | Auth (permission / scope) | Purpose |
|---|---|---|---|
| POST | `/library/libraries` | `library:Audit` / tenant | Create partner library |
| GET | `/library/libraries` | `library:Audit` / tenant | List libraries (paginated) |
| GET | `/library/libraries/{Id}` | `library:Audit` / library | Get library by ID |
| PATCH | `/library/libraries/{Id}` | `library:Audit` / library | Update library details |
| DELETE | `/library/libraries/{Id}` | `library:Audit` / library | Delete library |
| POST | `/library/libraries/{Id}/resources` | `library:AttachCourses` / library | Authorize resource for library |
| DELETE | `/library/libraries/{Id}/resources` | `library:AttachCourses` / library | Deauthorize resource from library |
| POST | `/library/libraries/{LibraryId}/access-codes/generate` | `library:GenerateCodes` / library | Mint a batch of access codes |
| POST | `/library/admin/access-codes/generate-single` | `library:GenerateCodes` / tenant | Mint one admin/unassigned code |
| POST | `/library/access-codes/batches/{BatchId}/distribute` | `library:ManageInventory` / tenant (`LibraryManager` only) | Mark batch as distributed |
| POST | `/library/access-codes/sell` | `library:SellCodes` / owning library (or tenant for unassigned admin code) | Record point-of-sale sale (incl. late sale on unsold `Redeemed`) |
| POST | `/library/access-codes/void` | `library:ManageInventory` / tenant (`LibraryManager` only) | Void a single access code |
| POST | `/library/access-codes/batches/{BatchId}/void` | `library:ManageInventory` / tenant (+ owning library check in handler) | Recall/void an entire batch |
| GET | `/library/access-codes/search` | `library:SellCodes` / library if `libraryId`, else tenant | POS code lookup (exact hash match only; zero plaintext/hash fields) |
| GET | `/library/libraries/{LibraryId}/access-codes` | `library:Audit` / library | List library access code summaries (paginated, hashed-only invariant) |
| GET | `/library/access-codes/batches/{BatchId}` | `library:Audit` / owning library or tenant | Get batch lifecycle status counts |
| POST | `/library/redeem` | `courses:Enroll` / tenant | Redeem a code for the logged-in user |
| GET | `/library/libraries/{LibraryId}/audit-logs` | `library:Audit` / library | Redemption audit logs (paginated) |
| GET | `/library/audit-logs` | `library:Audit` / library if `libraryId`, else tenant | Append-only inventory audit logs across all actions (paginated) |
| GET | `/library/analytics/funnel` | `library:Audit` / library if `LibraryId`, else tenant | Access-code lifecycle funnel |
| GET | `/library/analytics/revenue` | `library:Audit` / library if `LibraryId`, else tenant | Revenue by period/currency |
| GET | `/library/analytics/fraud-queue` | `library:Audit` / library if `LibraryId`, else tenant | Fraud flags |
| GET | `/library/analytics/provisioning-queue` | `library:Audit` / library if `LibraryId`, else tenant | Failed/parked provisioning queue |

---

## Libraries

### POST `/library/libraries`
- **Endpoint:** `.../Presentation/Endpoints/Libraries/CreateLibrary/CreateLibraryEndpoint.cs` (`CreateLibraryEndpoint`)
- **Auth:** `library:Audit` on tenant ARN.
- **Request body (`CreateLibraryRequest`):** `Name: string`, `Address: string`, `ContactNumber: string`. Validation: all non-empty; max lengths 256 / 512 / 32.
- **Response:** `201 Created`, `Location: /library/libraries/{Id}`, body `CreateLibraryResponse { Id: Guid }`.
- **Errors:** `400` validation; `401` unauthenticated / `Tenant.NotFound`; `403` missing permission.

### GET `/library/libraries`
- **Endpoint:** `.../Endpoints/Libraries/ListLibraries/ListLibrariesEndpoint.cs` (`ListLibrariesEndpoint`)
- **Auth:** `library:Audit` on tenant ARN.
- **Request query (`ListLibrariesRequest`):** `Page: int = 1`, `PerPage: int = 10`. Validation: `Page >= 1`, `PerPage` in `1..100`.
- **Response:** `200 OK`, `PagedResult<LibraryDto>` where `LibraryDto { Id: Guid, Name: string, Address: string, ContactNumber: string, AllowedResources: List<string> }` and `PagedResult<T> { Items: IEnumerable<T>, TotalCount: int, CurrentPage: int, PageSize: int, TotalPages: int, HasNextPage: bool, HasPreviousPage: bool }`.
- **Errors:** `400` validation (`Page < 1` or `PerPage` outside `1..100`); `401`; `403`.

### GET `/library/libraries/{Id}`
- **Endpoint:** `.../Endpoints/Libraries/GetLibrary/GetLibraryEndpoint.cs` (`GetLibraryEndpoint`)
- **Auth:** `library:Audit` on `ResourceArn.ForLibrary(tenantId, Id)`.
- **Request:** `Id: Guid` from route.
- **Response:** `200 OK`, `LibraryDto` (shape above).
- **Errors:** `401`; `403`; `404` `Library.NotFound`.

### PATCH `/library/libraries/{Id}`
- **Endpoint:** `.../Endpoints/Libraries/UpdateLibrary/UpdateLibraryEndpoint.cs` (`UpdateLibraryEndpoint`)
- **Auth:** `library:Audit` on `ResourceArn.ForLibrary(tenantId, Id)`.
- **Request:** `Id: Guid` route; body `Name: string`, `Address: string`, `ContactNumber: string`. Validation: `Id` non-empty; strings non-empty with max 256 / 512 / 32.
- **Response:** `204 No Content`.
- **Errors:** `400` validation; `401`; `403`; `404` `Library.NotFound`.

### DELETE `/library/libraries/{Id}`
- **Endpoint:** `.../Endpoints/Libraries/DeleteLibrary/DeleteLibraryEndpoint.cs` (`DeleteLibraryEndpoint`)
- **Auth:** `library:Audit` on `ResourceArn.ForLibrary(tenantId, Id)`.
- **Request:** `Id: Guid` route.
- **Response:** `204 No Content`.
- **Errors:** `401`; `403`; `404` `Library.NotFound`.

### POST `/library/libraries/{Id}/resources`
- **Endpoint:** `.../Endpoints/Libraries/AuthorizeResource/AuthorizeResourceEndpoint.cs` (`AuthorizeResourceEndpoint`)
- **Auth:** `library:AttachCourses` on `ResourceArn.ForLibrary(tenantId, Id)`.
- **Request:** `Id: Guid` route; body `ResourceArn: string`. Validation: both non-empty; ARN must match `az:{service}:{tenantId}:{path}`.
- **Response:** `204 No Content`.
- **Errors:** `400` validation / invalid `ResourceArn` (`Identity.Application`); `401`; `403`; `404` `Library.NotFound`; `409` `Library.ResourceAlreadyAuthorized`.

### DELETE `/library/libraries/{Id}/resources`
- **Endpoint:** `.../Endpoints/Libraries/DeauthorizeResource/DeauthorizeResourceEndpoint.cs` (`DeauthorizeResourceEndpoint`)
- **Auth:** `library:AttachCourses` on `ResourceArn.ForLibrary(tenantId, Id)`.
- **Request:** `Id: Guid` route; body `ResourceArn: string`. Validation: both non-empty; valid ARN format.
- **Response:** `204 No Content`.
- **Errors:** `400` validation / invalid ARN; `401`; `403`; `404` `Library.NotFound` or `Library.ResourceNotAuthorized`.

---

## Access Codes — Minting, Distribution, Sales, Voids

### POST `/library/libraries/{LibraryId}/access-codes/generate`
- **Endpoint:** `.../Endpoints/AccessCodes/GenerateBatch/GenerateBatchEndpoint.cs` (`GenerateBatchEndpoint`)
- **Auth:** `library:GenerateCodes` on `ResourceArn.ForLibrary(tenantId, LibraryId)`.
- **Request:** `LibraryId: Guid` route; body `Quantity: int`, `StrategyId: string = "enroll-course"`, `TargetResourceArn: string`, `FaceValue: decimal`, `Metadata: Dictionary<string, object> = {}`. Validation: `LibraryId` non-empty; `0 < Quantity <= 1000`; `StrategyId`/`TargetResourceArn` non-empty; `0 < FaceValue <= 1000`; metadata keys `plan` or `planId` must parse as GUIDs (`Library.Batch.InvalidMetadata`). Library must already be authorized for `TargetResourceArn` (`AllowedResources` match).
- **Response:** `201 Created` (`Location: /library/access-codes/batches/{BatchId}`), body `GenerateBatchResponse { BatchId: Guid, GeneratedCount: int, Codes: List<string> }` (plaintext codes returned once).
- **Errors:** `400` validation / invalid ARN / `Library.Batch.InvalidMetadata`; `401` `Tenant.NotFound`; `403` missing permission or `Library.Batch.Forbidden`; `404` `Library.NotFound`.

### POST `/library/admin/access-codes/generate-single`
- **Endpoint:** `.../Endpoints/AccessCodes/GenerateAdminCode/GenerateAdminCodeEndpoint.cs` (`GenerateAdminCodeEndpoint`)
- **Auth:** `library:GenerateCodes` on tenant ARN.
- **Request body (`GenerateAdminCodeRequest`):** `TargetResourceArn: string`, `Metadata: Dictionary<string, object>?`. (`StrategyId` is not exposed on the DTO; the command defaults it to `"enroll-course"`.) Validation: `TargetResourceArn` non-empty; valid ARN format.
- **Response:** `201 Created` (`Location: /library/admin/access-codes/{CodeId}`), body `GenerateAdminCodeResponse { CodeId: Guid, PlainTextCode: string }`. Creates an unassigned (`LibraryId = null`) code prefixed `ADM-`.
- **Errors:** `400` validation / invalid ARN; `401` `Tenant.NotFound`; `403` missing permission.

### POST `/library/access-codes/batches/{BatchId}/distribute`
- **Endpoint:** `.../Endpoints/AccessCodes/DistributeBatch/DistributeBatchEndpoint.cs` (`DistributeBatchEndpoint`)
- **Auth:** `library:ManageInventory` on tenant ARN (`LibraryManagerAccess` only).
- **Request:** `BatchId: Guid` route/body. Validation: `BatchId` non-empty.
- **Response:** `204 No Content`.
- **Errors:** `400` validation; `401` unauthenticated / `Tenant.NotFound`; `403`; `404` `Batch.NotFound`; `409` `AccessCode.InvalidStatus` when no codes in the batch are `Minted`.

### POST `/library/access-codes/sell`
- **Endpoint:** `.../Endpoints/AccessCodes/SellCode/SellCodeEndpoint.cs` (`SellCodeEndpoint`)
- **Auth:** `library:SellCodes`. Endpoint initially checks `ResourceArn.ForLibrary(tenantId, LibraryId)` when `LibraryId` is supplied, otherwise tenant ARN. After loading the code, the handler re-evaluates `library:SellCodes` against `ResourceArn.ForLibrary(accessCode.TenantId, accessCode.LibraryId)` for assigned codes, or `ResourceArn.ForTenant(accessCode.TenantId)` for unassigned admin codes (`LibraryId == null`); mismatch returns `403`. A Worker scoped to Library A cannot sell a code owned by Library B even when passing `LibraryId = A`.
- **Request body (`SellCodeRequest`):** `RawCode: string`, `LibraryId: Guid?`. Validation: `RawCode` non-empty.
- **Response:** `201 Created` (`Location: /library/access-codes/sales/{Id}`), body `SellCodeResponse { Id: Guid, AccessCodeId: Guid, LibraryId: Guid, Price: decimal, Currency: string, SoldAt: DateTime }`. Price/currency snapshot from code metadata (`FaceValue`, `Currency`, default `USD`); creates immutable `SaleRecord`. Transitions `Distributed → Sold`. On a `Redeemed` code with no existing `SaleRecord` (late POS sale), records the immutable `SaleRecord`, keeps status `Redeemed`, and clears the `UnsoldRedemption` fraud flag from `GET /library/analytics/fraud-queue`. Duplicate sales return `409 AccessCode.AlreadySold`.
- **Errors:** `400` validation / `AccessCode.MissingLibrary`; `401` `User.Unauthenticated`; `403` `AccessCode.TenantMismatch` / missing permission on owning library or tenant; `404` `AccessCode.NotFound`; `409` `AccessCode.AlreadySold`, `AccessCode.InvalidStatus`, or `AccessCode.Expired`.

### POST `/library/access-codes/void`
- **Endpoint:** `.../Endpoints/AccessCodes/VoidCode/VoidCodeEndpoint.cs` (`VoidCodeEndpoint`)
- **Auth:** `library:ManageInventory` on tenant ARN (`LibraryManagerAccess` only).
- **Request body (`VoidCodeRequest`):** `RawCode: string`, `Reason: string`. Validation: both non-empty; `Reason` max 512.
- **Response:** `204 No Content`. Voiding a redeemed code emits a revocation integration event for the redeeming user.
- **Errors:** `400` validation / `AccessCode.EmptyReason`; `401`; `403` `AccessCode.TenantMismatch` / missing permission; `404` `AccessCode.NotFound`; `409` `AccessCode.AlreadyVoided` or `AccessCode.InvalidStatus` (e.g., expired).

### POST `/library/access-codes/batches/{BatchId}/void`
- **Endpoint:** `.../Endpoints/AccessCodes/VoidBatch/VoidBatchEndpoint.cs` (`VoidBatchEndpoint`)
- **Auth:** `library:ManageInventory` on tenant ARN (`LibraryManagerAccess` only). Additionally, if the batch is library-bound, the handler re-evaluates `library:ManageInventory` on the owning library ARN via `IPolicyEvaluatorService`.
- **Request:** `BatchId: Guid` route; body `Reason: string`. Validation: `BatchId` non-empty; `Reason` non-empty, max 512.
- **Response:** `200 OK`, `VoidBatchResponse { BatchId: Guid, TotalCodes: int, VoidedCount: int, SkippedCount: int, VoidedCodeIds: List<Guid> }`. Terminal `Voided`/`Expired` codes are skipped idempotently.
- **Errors:** `400` validation / `Batch.OverCap` (batch > 500 codes, nothing modified); `401` `Tenant.NotFound`; `403` missing permission; `404` `Batch.NotFound`.

---

## Redemption

### POST `/library/redeem`
- **Endpoint:** `.../Endpoints/RedeemCode/RedeemCodeEndpoint.cs` (`RedeemCodeEndpoint`)
- **Auth:** `courses:Enroll` on tenant ARN; user must be logged in.
- **Request body (`RedeemCodeRequest`):** `RawCode: string`. No FluentValidation validator on the endpoint/command.
- **Response:** `200 OK` with empty body. Same user re-redeeming the same code is idempotent (`200`). Records `RedemptionAuditLog`, raises fraud flag `UnsoldRedemption` if no sale record exists, and publishes the redemption event for Courses provisioning.
- **Errors:** `401` `User.Unauthenticated`; `403` `AccessCode.TenantMismatch` / missing permission; `404` `AccessCode.NotFound`; `409` `AccessCode.InvalidStatus` (e.g., minted/already redeemed by another user) or `AccessCode.Expired`.

---

## Access Codes — Search & Inventory Reads (Hashed-Only Invariant)

Access codes are stored **hashed only**. Plaintext is returned once at mint time and is never stored, logged, or returned in any read/search DTO. `AccessCodeSummaryDto` contains zero plaintext or hash fields: `{ Id, BatchId?, LibraryId?, TargetResourceArn, Status, FaceValue, Currency, SoldAt?, RedeemedAt?, VoidedAt? }`.

### GET `/library/access-codes/search`
- **Endpoint:** `.../Endpoints/AccessCodes/SearchAccessCodes/SearchAccessCodesEndpoint.cs` (`SearchAccessCodesEndpoint`)
- **Auth:** `library:SellCodes` on `ResourceArn.ForLibrary(tenantId, LibraryId)` when `LibraryId` is supplied, otherwise `ResourceArn.ForTenant(tenantId)`. Library-scoped Workers must pass their own `libraryId` (omitting `libraryId` or passing another library returns `403`).
- **Request query (`SearchAccessCodesRequest`):** `LibraryId: Guid?`, `RawCode: string?` (exact hash-normalized match only via `IPasswordHasher.HashPassword`; never substring/LIKE/prefix search and never logged), `BatchId: Guid?`, `Status: string?` (`Minted|Distributed|Sold|Redeemed|Voided|Expired`), `Page: int = 1`, `PerPage: int = 25` (`1..100`).
- **Response:** `200 OK`, `PagedResult<AccessCodeSummaryDto>`.
- **Errors:** `400` validation (empty GUID, invalid `Status`, invalid paging); `401`; `403` missing permission or cross-library access.

### GET `/library/libraries/{LibraryId}/access-codes`
- **Endpoint:** `.../Endpoints/AccessCodes/GetLibraryAccessCodes/GetLibraryAccessCodesEndpoint.cs` (`GetLibraryAccessCodesEndpoint`)
- **Auth:** `library:Audit` on `ResourceArn.ForLibrary(tenantId, LibraryId)`.
- **Request:** `LibraryId: Guid` route; query `Status: string?`, `BatchId: Guid?`, `Page: int = 1`, `PerPage: int = 25` (`1..100`).
- **Response:** `200 OK`, `PagedResult<AccessCodeSummaryDto>`.
- **Errors:** `400` validation; `401`; `403`.

### GET `/library/access-codes/batches/{BatchId}`
- **Endpoint:** `.../Endpoints/AccessCodes/GetBatchStatus/GetBatchStatusEndpoint.cs` (`GetBatchStatusEndpoint`)
- **Auth:** Authenticated caller; handler evaluates `library:Audit` against the owning library ARN when the batch is library-bound, or the tenant ARN for unassigned batches (no tenant-level preprocessor gate so library-scoped callers are not rejected before owning-library evaluation).
- **Request:** `BatchId: Guid` route.
- **Response:** `200 OK`, `BatchStatusDto { BatchId, LibraryId?, TargetResourceArn, TotalCodes, Minted, Distributed, Sold, Redeemed, Voided, Expired, CreatedAt }`.
- **Errors:** `400` empty `BatchId`; `401`; `403`; `404` `Batch.NotFound`.

---

## Audit Logs

### GET `/library/libraries/{LibraryId}/audit-logs`
- **Endpoint:** `.../Endpoints/RedemptionAuditLogs/GetRedemptionLogsEndpoint.cs` (`GetRedemptionLogsEndpoint`)
- **Auth:** `library:Audit` on `ResourceArn.ForLibrary(tenantId, LibraryId)`.
- **Request:** `LibraryId: Guid` route (required, non-empty); query `From: DateOnly?`, `To: DateOnly?`, `Page: int = 1`, `PageSize: int = 50`.
- **Response:** `200 OK`, `PagedResult<RedemptionAuditLogDto>` where `RedemptionAuditLogDto { Id: Guid, AccessCodeId: Guid, LibraryId: Guid?, RedeemedByUserId: Guid, StrategyId: string, TargetResourceArn: string, RedeemedAt: DateTime, IpAddress: string?, DeviceFingerprint: string? }`.
- **Errors:** `400` missing/empty `LibraryId`; `401`; `403`.

### GET `/library/audit-logs`
- **Endpoint:** `.../Endpoints/AuditLogs/GetAuditLogsEndpoint.cs` (`GetAuditLogsEndpoint`)
- **Auth:** `library:Audit` on `ResourceArn.ForLibrary(tenantId, LibraryId)` when `LibraryId` is supplied, otherwise `ResourceArn.ForTenant(tenantId)` (tenant-wide across all libraries).
- **Request query (`GetAuditLogsRequest`):** `LibraryId: Guid?`, `Action: string?` (`Generated|Distributed|Sold|Redeemed|Voided|Expired`; `Generated` maps to stored `"Minted"` action), `From: DateOnly?`, `To: DateOnly?`, `Page: int = 1`, `PerPage: int = 50` (`1..100`).
- **Response:** `200 OK`, `PagedResult<LibraryAuditLogDto>` where `LibraryAuditLogDto { Id: Guid, EventId: Guid, AggregateId: Guid, LibraryId: Guid?, ActorUserId: Guid?, Action: string, Payload: JsonElement, OccurredAt: DateTime }`.
- **Errors:** `400` validation (empty `LibraryId`, invalid `Action`, invalid paging); `401`; `403`.

---

## Analytics

All four analytics endpoints are `GET`, require `library:Audit`, accept an optional `LibraryId: Guid?` query parameter (validated: null or non-empty GUID), and choose scope as `ResourceArn.ForLibrary(tenantId, LibraryId)` when a non-empty `LibraryId` is supplied, otherwise tenant ARN. Each returns `200 OK`; errors are `400` invalid `LibraryId`, `401`, `403`.

### GET `/library/analytics/funnel`
- **Endpoint:** `.../Endpoints/Analytics/GetFunnel/GetFunnelEndpoint.cs` (`GetLibraryFunnelEndpoint`)
- **Response:** `LibraryFunnelDto { LibraryId: Guid?, TotalMinted, Distributed, Sold, Redeemed, Voided, Expired, Outstanding, VoidedAfterSale: int, Batches: List<LibraryBatchFunnelDto> }`; `LibraryBatchFunnelDto { LibraryId, BatchId: Guid, Minted, Distributed, Sold, Redeemed, Voided, Expired, Outstanding, VoidedAfterSale: int }`. Tenant-wide when `LibraryId` omitted.

### GET `/library/analytics/revenue`
- **Endpoint:** `.../Endpoints/Analytics/GetRevenue/GetRevenueEndpoint.cs` (`GetLibraryRevenueEndpoint`)
- **Response:** `LibraryRevenueDto { LibraryId: Guid?, TotalRevenue: decimal, TotalSales: int, Periods: List<LibraryRevenuePeriodDto>, Libraries: List<LibraryRevenueLibraryDto> }`; `LibraryRevenuePeriodDto { Period: string, SalesCount: int, ByCurrency: List<LibraryRevenueCurrencyDto> }`; `LibraryRevenueCurrencyDto { Currency: string, Revenue: decimal }`; `LibraryRevenueLibraryDto { LibraryId: Guid?, TotalRevenue: decimal, TotalSales: int }`. Derived from sale records only.

### GET `/library/analytics/fraud-queue`
- **Endpoint:** `.../Endpoints/Analytics/GetFraudQueue/GetFraudQueueEndpoint.cs` (`GetFraudQueueEndpoint`)
- **Response:** `List<FraudFlagDto>` where `FraudFlagDto { Type: string, AccessCodeId: Guid, LibraryId: Guid?, OccurredAt: DateTime, Details: string, RelatedAuditEntries: List<LibraryAuditEntryRefDto> }`; `LibraryAuditEntryRefDto { EventId, AggregateId: Guid, Action: string, ActorUserId: Guid?, OccurredAt: DateTime }`. Covers unsold redemptions, void-after-redeem, and redemption velocity anomalies.

### GET `/library/analytics/provisioning-queue`
- **Endpoint:** `.../Endpoints/Analytics/GetProvisioningQueue/GetProvisioningQueueEndpoint.cs` (`GetProvisioningQueueEndpoint`)
- **Response:** `List<FailedProvisioningDto>` where `FailedProvisioningDto { AccessCodeId, UserId: Guid, TargetResourceArn: string, Status: string, FailureReason: string?, RetryCount: int, CreatedAt: DateTime, LastAttemptedAt: DateTime, LibraryId: Guid?, RedeemedAt: DateTime? }`. Joined with Courses provisioning state via cross-module read service.
