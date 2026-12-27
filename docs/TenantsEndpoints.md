# Tenants Module — HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/**` and `TenantsModule.cs`.
All endpoints are FastEndpoints endpoints with tag `Tenants`, auto-discovered from the `AlphaZero.Modules.Tenants.Presentation` assembly (no module-specific route prefix). None are feature-flagged or conditionally registered.

**Overview**
- **Management API** (`/tenants`, `/tenants/{Id}`, `/tenants/{Id}/activate|suspend|deactivate`): authenticated, permission-gated CRUD and lifecycle operations on academy tenants. `POST`/`GET /tenants` act at the global app scope (`ResourceArn.AppUrn`); `{Id}`-scoped operations use `ResourceArn.ForTenant(Id)`.
- **Public Lookup** (`GET /tenants/lookup`): anonymous, edge-cacheable subdomain resolution used to bootstrap tenant branding.
- **Auth model**: `AccessControl("<permission>", resource)` attaches a global access-control requirement (permission action + resource ARN) enforced by the shared authorization pipeline: unauthenticated → `401`, missing permission → `403`. Error bodies use the shared `{ status, title, errors[] }` shape.
- **Statuses**: `Active`, `Suspended`, `Deactivated`. Deactivation/delete is a soft delete; the subdomain remains reserved forever (`IsSubdomainUniqueAsync` ignores soft-delete filters and includes `Deactivated` rows).
- `TenantsModule.cs` contains only DI/bus/outbox wiring; it declares no endpoints or feature switches.

## Quick reference

| Method | Route | Auth | Purpose |
|---|---|---|---|
| `POST` | `/tenants` | `tenants:Manage` (global app) | Create a tenant with subdomain + branding |
| `GET` | `/tenants` | `tenants:View` (global app) | Paginated, searchable tenant list |
| `GET` | `/tenants/{Id}` | `tenants:View` (tenant-scoped) | Get tenant details by ID |
| `PUT` | `/tenants/{Id}` | `tenants:Manage` (tenant-scoped) | Update tenant name and branding |
| `PATCH` | `/tenants/{Id}/suspend` | `tenants:Manage` (tenant-scoped) | Active → Suspended |
| `PATCH` | `/tenants/{Id}/activate` | `tenants:Manage` (tenant-scoped) | Suspended → Active |
| `PATCH` | `/tenants/{Id}/deactivate` | `tenants:Manage` (tenant-scoped) | Deactivate + soft-delete tenant |
| `DELETE` | `/tenants/{Id}` | `tenants:Manage` (tenant-scoped) | Delete tenant (soft-delete + Deactivated) |
| `GET` | `/tenants/lookup?subdomain=` | Anonymous | Public lookup of tenant + branding by subdomain |

---

## Management — CRUD

### 1. `POST /tenants`
- **Endpoint:** `CreateTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/CreateTenant/CreateTenantEndpoint.cs`
- **Purpose:** Provisions a new academy tenant with its own subdomain and branding; new tenants start `Active`.
- **Auth:** `tenants:Manage` on `ResourceArn.AppUrn`.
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
- **Purpose:** Returns a paginated list of tenants ordered by name, with optional case-insensitive `ILIKE` search over name and subdomain.
- **Auth:** `tenants:View` on `ResourceArn.AppUrn`.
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
- **Purpose:** Retrieves configuration, branding, and status metadata for one tenant.
- **Auth:** `tenants:View` on `ResourceArn.ForTenant(Id)`.
- **Inputs:** route `Id: Guid`.
- **Response:** `200 OK`, `TenantDto`:
  `{ id: Guid, name: string, subdomain: string, logoUrl?: string, primaryColor: string, secondaryColor?: string, darkModeLogoUrl?: string, faviconUrl?: string, status: "Active"|"Suspended"|"Deactivated", createdAt: DateTime }`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound`.

### 4. `PUT /tenants/{Id}`
- **Endpoint:** `UpdateTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/UpdateTenant/UpdateTenantEndpoint.cs`
- **Purpose:** Updates tenant display name and branding (subdomain is immutable).
- **Auth:** `tenants:Manage` on `ResourceArn.ForTenant(Id)`.
- **Request** (`UpdateTenantRequest`):
  - `id: Guid` (route `{Id}`) — must not be empty.
  - `name: string` — required, not empty, max 256.
  - `primaryColor?: string | null` — optional; if non-blank must match `^#[0-9A-Fa-f]{6}$`; blank/null resets to default `#2563eb`.
  - `secondaryColor?: string | null` — optional; if non-blank must match `^#[0-9A-Fa-f]{6}$`.
  - `logoUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
  - `darkModeLogoUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
  - `faviconUrl?: string | null` — optional; max 512; absolute `http`/`https` URL.
- **Response:** `204 No Content`.
- **Notable errors:** `400` validation / `Branding.InvalidHexFormat`; `401`; `403`; `404` `Tenant.NotFound`; `409` `Tenant.Deactivated` (cannot update a deactivated tenant/branding).

---

## Management — Lifecycle

### 5. `PATCH /tenants/{Id}/suspend`
- **Endpoint:** `SuspendTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/SuspendTenant/SuspendTenantEndpoint.cs`
- **Purpose:** Transitions an `Active` tenant to `Suspended` without deleting data or branding.
- **Auth:** `tenants:Manage` on `ResourceArn.ForTenant(Id)`.
- **Inputs:** route `Id: Guid` (no body; default accepts cleared).
- **Response:** `204 No Content`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound`, `409` `Tenant.AlreadySuspended` / `Tenant.Deactivated`.

### 6. `PATCH /tenants/{Id}/activate`
- **Endpoint:** `ActivateTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/ActivateTenant/ActivateTenantEndpoint.cs`
- **Purpose:** Transitions a `Suspended` tenant back to `Active`.
- **Auth:** `tenants:Manage` on `ResourceArn.ForTenant(Id)`.
- **Inputs:** route `Id: Guid` (no body; default accepts cleared).
- **Response:** `204 No Content`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound`, `409` `Tenant.AlreadyActive` / `Tenant.Deactivated`.

### 7. `PATCH /tenants/{Id}/deactivate`
- **Endpoint:** `DeactivateTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/DeactivateTenant/DeactivateTenantEndpoint.cs`
- **Purpose:** Sets status to `Deactivated` and soft-deletes the tenant; the subdomain remains permanently reserved.
- **Auth:** `tenants:Manage` on `ResourceArn.ForTenant(Id)`.
- **Inputs:** route `Id: Guid` (no body; default accepts cleared).
- **Response:** `204 No Content`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound`, `409` `Tenant.AlreadyDeactivated`.
- **Note:** Semantically identical to `DELETE /tenants/{Id}` (both deactivate + soft-delete).

### 8. `DELETE /tenants/{Id}`
- **Endpoint:** `DeleteTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/DeleteTenant/DeleteTenantEndpoint.cs`
- **Purpose:** Deletes a tenant (sets `Deactivated` and soft-deletes it); subdomain stays reserved.
- **Auth:** `tenants:Manage` on `ResourceArn.ForTenant(Id)`.
- **Inputs:** route `Id: Guid`.
- **Response:** `204 No Content`.
- **Notable errors:** `401`, `403`, `404` `Tenant.NotFound`, `409` `Tenant.AlreadyDeactivated`.
- **Note:** Shares the same application behavior as `PATCH /tenants/{Id}/deactivate`; both call `Tenant.Deactivate()` then repository `Remove`.

---

## Public Lookup

### 9. `GET /tenants/lookup`
- **Endpoint:** `LookupTenantEndpoint` — `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/LookupTenant/LookupTenantEndpoint.cs`
- **Purpose:** Publicly resolves an academy's metadata and dynamic branding from its subdomain (for tenant bootstrap/white-label UI).
- **Auth:** Anonymous (`AllowAnonymous()`).
- **Query parameters** (`LookupTenantRequest`):
  - `subdomain?: string` — required, not empty; max 64; trimmed + lowercased; same subdomain pattern as creation (`^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$`). Reserved list is not checked here.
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
  Response header: `Cache-Control: public, max-age=300, s-maxage=86400, stale-while-revalidate=86400`.
- **Notable errors:**
  - `400` missing/invalid/oversized subdomain.
  - `404` `Tenant.NotFound` — also returned for `Deactivated` and soft-deleted tenants (only `Active` and `Suspended` are served).

---

## Shared request/response types

- **Validation source:** FluentValidation validators in `src/alphazero-api/Modules/Tenants/Application/Tenants/**` plus shared rules in `TenantValidationRules.cs`; validation failures return `400` with the shared error envelope.
- **`TenantDto`** (`Application/Queries/TenantDto.cs`): `Id`, `Name`, `Subdomain`, `LogoUrl`, `PrimaryColor`, `SecondaryColor`, `DarkModeLogoUrl`, `FaviconUrl`, `Status` (string), `CreatedAt`.
- **Error mapping:** `Validation`/`Failure` → `400`, `NotFound` → `404`, `Conflict` → `409`, `Unauthorized` → `401`, `Forbidden` → `403`; multiple errors always `400`.
- **No feature flag / conditional registration** exists for any endpoint in the Presentation layer.
