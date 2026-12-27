# Tenants Module — HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/**` and `TenantsModule.cs`.
All endpoints are FastEndpoints endpoints with tag `Tenants`, auto-discovered from the `AlphaZero.Modules.Tenants.Presentation` assembly (no module-specific route prefix). None are feature-flagged or conditionally registered.

**Overview**
- **Management API** (`/tenants`, `/tenants/{Id}`, `/tenants/{Id}/activate|suspend|deactivate`): authenticated, permission-gated CRUD and lifecycle operations on Academies (Tenants).
  - `POST /tenants` and `GET /tenants` evaluate against the canonical platform root **`az:platform:global:root`** (`ResourceArn.AppUrn`).
  - `{Id}`-scoped operations (`GET/PUT/PATCH/DELETE /tenants/{Id}`) evaluate against **`az:tenant:{Id}:tenant/{Id}`** (`ResourceArn.ForTenant(routeId)`) **without** requiring a caller `tid` claim or `X-TenantId` header (ADR-0017 D1.5). Platform actors pass via `az:*:*:*`; Academy callers pass only for their own `Id` and receive `403` for any other Academy.
- **Public Lookup** (`GET /tenants/lookup`): anonymous, edge-cacheable subdomain resolution used to bootstrap Academy branding.
- **Auth model**: `AccessControl("<permission>", resource)` attaches a `GlobalAccessControlRequirement` (permission action + resource ARN) enforced by the shared authorization pipeline: unauthenticated → `401`, missing permission → `403`. Error bodies use the shared `{ status, title, errors[] }` shape.
- **Server-side lifecycle guard (ADR-0017 D1.7)**:
  - `POST /identity/auth/exchange-tenant-token` and `POST /identity/auth/login-principal` (for non-empty `TenantId`) verify the target Academy exists and is `Active` (`403 Tenant.Suspended` for suspended Academies, `404 Tenant.NotFound` for unknown/deactivated Academies). Platform principal logins with `TenantId == Guid.Empty` are exempt.
  - `TenantLifecyclePreprocessor` enforces the same cached check (`tenant:status:{tenantId}`, tag `tenant-status:{tenantId}`, 5 min TTL, post-commit eviction) on Academy-plane requests. Platform routes (`/tenants/**` and `GlobalAccessControlRequirement` endpoints) remain exempt so operators can inspect and reactivate suspended Academies.
- **Statuses**: `Active`, `Suspended`, `Deactivated`. Deactivation/delete is a soft delete; the Subdomain remains reserved forever (`IsSubdomainUniqueAsync` ignores soft-delete filters and includes `Deactivated` rows). Because soft-deleted rows are filtered out at the API layer, subsequent `GET/PUT/PATCH/DELETE /tenants/{Id}` calls return `404 Tenant.NotFound`.
- **MVP scope boundaries (ADR-0016)**:
  - **No `/tenants/stats` Global Health dashboard** (D0.6 — deferred).
  - **White-label "theme"** (D0.7): defined strictly as the existing 2 hex colors (`primaryColor`, `secondaryColor`) and 3 absolute HTTP/HTTPS URLs (`logoUrl`, `darkModeLogoUrl`, `faviconUrl`). No extra design-token schema or dedicated Tenants logo upload endpoint exists in MVP.
  - **No cross-module `/tenants/{Id}/summary` endpoint** (D0.12 — deferred).
- `TenantsModule.cs` contains only DI/bus/outbox wiring; it declares no endpoints or feature switches.

## Quick reference

| Method | Route | Auth (Permission + ARN) | Purpose |
|---|---|---|---|
| `POST` | `/tenants` | `tenants:Manage` on `az:platform:global:root` | Create an Academy with subdomain + branding |
| `GET` | `/tenants` | `tenants:List` on `az:platform:global:root` (platform-only) | Paginated, searchable Academy list |
| `GET` | `/tenants/{Id}` | `tenants:View` on `az:tenant:{Id}:tenant/{Id}` | Get Academy details by ID |
| `PUT` | `/tenants/{Id}` | `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` | Update Academy name and branding |
| `PATCH` | `/tenants/{Id}/suspend` | `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` | Active → Suspended |
| `PATCH` | `/tenants/{Id}/activate` | `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` | Suspended → Active |
| `PATCH` | `/tenants/{Id}/deactivate` | `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` | Deactivate + soft-delete Academy (alias of `DELETE`) |
| `DELETE` | `/tenants/{Id}` | `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` | Delete Academy (soft-delete + Deactivated) |
| `GET` | `/tenants/lookup?subdomain=` | Anonymous | Public lookup of Academy + branding by subdomain |

---

## Management — CRUD

### 1. `POST /tenants`
- **Endpoint:** `CreateTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/CreateTenant/CreateTenantEndpoint.cs`
- **Purpose:** Provisions a new Academy with its own Subdomain and branding; new Academies start `Active`.
- **Auth:** `tenants:Manage` on `az:platform:global:root` (`ResourceArn.AppUrn`).
- **Request body** (`CreateTenantRequest`, JSON):
  - `name: string` — required, not empty, max 256.
  - `subdomain: string` — required; trimmed + lowercased, max 64; pattern `^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$`; must not be in `ReservedSubdomains` (e.g. `www`, `api`, `admin`, `app`, `alphazero`, `support`, …) → `Tenant.SubdomainReserved`.
  - `logoUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
  - `primaryColor?: string | null` — optional; if non-blank must match `^#[0-9A-Fa-f]{6}$`; blank/null defaults to `#2563eb`.
  - `secondaryColor?: string | null` — optional; if non-blank must match `^#[0-9A-Fa-f]{6}$`.
  - `darkModeLogoUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
  - `faviconUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
- **Response:** `201 Created`, body `CreateTenantResponse { id: Guid }`; `Location: /tenants/{id}`.
- **Notable errors:**
  - `400` validation failure (field rules), `Branding.InvalidHexFormat`.
  - `401` unauthenticated; `403` missing `tenants:Manage`.
  - `409` `Tenant.SubdomainNotUnique` (pre-check or DB unique constraint `IX_Tenants_Subdomain`).

### 2. `GET /tenants`
- **Endpoint:** `ListTenantsEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/ListTenants/ListTenantsEndpoint.cs`
- **Purpose:** Returns a paginated list of Academies ordered by name, with optional case-insensitive `ILIKE` search over name and subdomain.
- **Auth:** Platform-only **`tenants:List`** on `az:platform:global:root` (`ResourceArn.AppUrn`). Granted to `SuperAdminAccess`, `TenantsManagerAccess`, and `AppSupportAccess`. Academy roles (`TenantAdminAccess`, `TenantSupportAccess`) receive `403`.
- **Query parameters** (`ListTenantsRequest`; defaults shown):
  - `q?: string` — search term, max 256.
  - `page: int = 1` — must be `>= 1`.
  - `perPage: int = 10` — must be between `1` and `100` (inclusive).
- **Response:** `200 OK`, `PagedResult<TenantDto>`:
  - `items: TenantDto[]` (`id`, `name`, `subdomain`, `logoUrl`, `primaryColor`, `secondaryColor`, `darkModeLogoUrl`, `faviconUrl`, `status`, `createdAt`)
  - `totalCount: int`, `currentPage: int`, `pageSize: int`
  - computed: `totalPages`, `hasNextPage`, `hasPreviousPage`.
- **Notable errors:** `400` invalid pagination/search, `401`, `403`.

### 3. `GET /tenants/{Id}`
- **Endpoint:** `GetTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/GetTenant/GetTenantEndpoint.cs`
- **Purpose:** Retrieves configuration, branding, and status metadata for one Academy.
- **Auth:** `tenants:View` on `az:tenant:{Id}:tenant/{Id}` (`ResourceArn.ForTenant(Id)`). No caller `tid` claim or `X-TenantId` header is required.
- **Inputs:** route `Id: Guid`.
- **Response:** `200 OK`, `TenantDto`:
  `{ id: Guid, name: string, subdomain: string, logoUrl?: string, primaryColor: string, secondaryColor?: string, darkModeLogoUrl?: string, faviconUrl?: string, status: "Active"|"Suspended"|"Deactivated", createdAt: DateTime }`.
- **Notable errors:** `401`, `403` (missing permission or cross-Academy caller), `404` `Tenant.NotFound` (unknown or deactivated/soft-deleted).

### 4. `PUT /tenants/{Id}`
- **Endpoint:** `UpdateTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/UpdateTenant/UpdateTenantEndpoint.cs`
- **Purpose:** Updates Academy display name and MVP branding (2 hex colors + 3 absolute URLs; Subdomain is immutable).
- **Auth:** `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` (`ResourceArn.ForTenant(Id)`). No caller `tid` claim or `X-TenantId` header is required.
- **Request** (`UpdateTenantRequest`):
  - `id: Guid` (route `{Id}`) — must not be empty.
  - `name: string` — required, not empty, max 256.
  - `primaryColor?: string | null` — optional; if non-blank must match `^#[0-9A-Fa-f]{6}$`; blank/null resets to default `#2563eb`.
  - `secondaryColor?: string | null` — optional; if non-blank must match `^#[0-9A-Fa-f]{6}$`.
  - `logoUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
  - `darkModeLogoUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
  - `faviconUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
- **Response:** `204 No Content`.
- **Notable errors:** `400` validation / `Branding.InvalidHexFormat`; `401`; `403`; `404` `Tenant.NotFound` (unknown or deactivated/soft-deleted).

---

## Management — Lifecycle

### 5. `PATCH /tenants/{Id}/suspend`
- **Endpoint:** `SuspendTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/SuspendTenant/SuspendTenantEndpoint.cs`
- **Purpose:** Transitions an `Active` Academy to `Suspended` without deleting data or branding. Immediately evicts server-side lookup and lifecycle-status caches post-commit.
- **Auth:** `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` (`ResourceArn.ForTenant(Id)`). No caller `tid` claim or `X-TenantId` header is required.
- **Inputs:** route `Id: Guid` (no body; default accepts cleared).
- **Response:** `204 No Content`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound` (unknown or deactivated/soft-deleted), `409` `Tenant.AlreadySuspended`.

### 6. `PATCH /tenants/{Id}/activate`
- **Endpoint:** `ActivateTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/ActivateTenant/ActivateTenantEndpoint.cs`
- **Purpose:** Transitions a `Suspended` Academy back to `Active`. Immediately evicts server-side lookup and lifecycle-status caches post-commit.
- **Auth:** `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` (`ResourceArn.ForTenant(Id)`). No caller `tid` claim or `X-TenantId` header is required.
- **Inputs:** route `Id: Guid` (no body; default accepts cleared).
- **Response:** `204 No Content`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound` (unknown or deactivated/soft-deleted), `409` `Tenant.AlreadyActive`.

### 7. `PATCH /tenants/{Id}/deactivate`
- **Endpoint:** `DeactivateTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/DeactivateTenant/DeactivateTenantEndpoint.cs`
- **Purpose:** Sets status to `Deactivated` and soft-deletes the Academy; the Subdomain remains permanently reserved. Evicts server-side lookup and lifecycle-status caches post-commit.
- **Auth:** `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` (`ResourceArn.ForTenant(Id)`). No caller `tid` claim or `X-TenantId` header is required.
- **Inputs:** route `Id: Guid` (no body; default accepts cleared).
- **Response:** `204 No Content`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound` (unknown or already deactivated/soft-deleted).
- **Alias note:** Semantically identical to `DELETE /tenants/{Id}`; both call `Tenant.Deactivate()` then repository `Remove` (soft-delete).

### 8. `DELETE /tenants/{Id}`
- **Endpoint:** `DeleteTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/DeleteTenant/DeleteTenantEndpoint.cs`
- **Purpose:** Soft-deletes and deactivates an Academy; its Subdomain stays permanently reserved. Evicts server-side lookup and lifecycle-status caches post-commit.
- **Auth:** `tenants:Manage` on `az:tenant:{Id}:tenant/{Id}` (`ResourceArn.ForTenant(Id)`). No caller `tid` claim or `X-TenantId` header is required.
- **Inputs:** route `Id: Guid`.
- **Response:** `204 No Content`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound` (unknown or already deactivated/soft-deleted).
- **Alias note:** Shares the same application behavior as `PATCH /tenants/{Id}/deactivate`; both call `Tenant.Deactivate()` then repository `Remove` (soft-delete).

---

## Public Lookup

### 9. `GET /tenants/lookup`
- **Endpoint:** `LookupTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/LookupTenant/LookupTenantEndpoint.cs`
- **Purpose:** Publicly resolves an Academy's metadata and dynamic branding from its Subdomain (for tenant bootstrap/white-label UI).
- **Auth:** Anonymous (`AllowAnonymous()`).
- **Query parameters** (`LookupTenantRequest`):
  - `subdomain?: string` — required, not empty; max 64; trimmed + lowercased; same Subdomain pattern as creation (`^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$`). Reserved list is not checked here.
- **Response:** `200 OK`, `LookupTenantResponse`:
  ```json
  {
    "id": "Guid",
    "subdomain": "string",
    "name": "string",
    "status": "Active | Suspended",
    "branding": {
      "primaryColor": "string",
      "secondaryColor": "string | null",
      "logoUrl": "string | null",
      "darkModeLogoUrl": "string | null",
      "faviconUrl": "string | null"
    }
  }
  ```
- **Caching & invalidation:**
  - Server-side `HybridCache` (`CachedTenantQueryService`): caches `Active` and `Suspended` lookups under `tenant:subdomain:{normalizedSubdomain}` (tag `tenant-branding:{normalizedSubdomain}`) for 1 hour. Null misses and `Deactivated` entries are never cached. `CachingTenantRepositoryDecorator` evicts both the lookup key/tag and the lifecycle status key/tag (`tenant:status:{tenantId}`, `tenant-status:{tenantId}`) strictly **post-commit** on update, suspend, activate, deactivate, and delete.
  - Edge / CDN header: `Cache-Control: public, max-age=60, s-maxage=60, stale-while-revalidate=60` (shortened from 86400s to bound CDN staleness after lifecycle or branding changes).
- **Notable errors:**
  - `400` missing/invalid/oversized subdomain.
  - `404` `Tenant.NotFound` — also returned for `Deactivated` and soft-deleted Academies (only `Active` and `Suspended` are served).

---

## Shared request/response types

- **Validation source:** FluentValidation validators in `src/alphazero-api/Modules/Tenants/Application/Tenants/**` plus shared rules in `TenantValidationRules.cs`; validation failures return `400` with the shared error envelope.
- **`TenantDto`** (`Application/Queries/TenantDto.cs`): `Id`, `Name`, `Subdomain`, `LogoUrl`, `PrimaryColor`, `SecondaryColor`, `DarkModeLogoUrl`, `FaviconUrl`, `Status` (string), `CreatedAt`.
- **Error mapping:** `Validation`/`Failure` → `400`, `NotFound` → `404`, `Conflict` → `409`, `Unauthorized` → `401`, `Forbidden` → `403`; multiple errors always `400`.
- **No feature flag / conditional registration** exists for any endpoint in the Presentation layer.
