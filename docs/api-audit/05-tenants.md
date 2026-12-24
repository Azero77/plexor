# 📝 Tenants Module API Audit

This file details all audited endpoints, request/response models, FluentValidation constraints, and ErrorOr error codes for the Tenants module.

---

### 1. `POST /tenants`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/CreateTenant/CreateTenantEndpoint.cs`
- **Endpoint:** `CreateTenantEndpoint`
- **Command:** `CreateTenantCommand(string Name, string Subdomain, string? LogoUrl, string? PrimaryColor, string? SecondaryColor, string? DarkModeLogoUrl, string? FaviconUrl)`
- **Request DTO:** `CreateTenantRequest { string Name, string Subdomain, string? LogoUrl, string? PrimaryColor, string? SecondaryColor, string? DarkModeLogoUrl, string? FaviconUrl }`
- **Response DTO:** `CreateTenantResponse(Guid Id)`
- **Success Status:** `201 Created`
- **Authorization:** `tenants:Manage` on `ResourceArn.AppUrn` (`az:app:global:app`)
- **FluentValidation Rules (`CreateTenantCommandValidator`):**
  - `Name`: NotEmpty, MaximumLength(256)
  - `Subdomain`: NotEmpty, MaximumLength(64), normalized to lowercase, matches `^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$` (lowercase letters, digits, and interior hyphens only; no leading or trailing hyphens), must not be in `ReservedSubdomains` (exact-match lowercase blocklist)
  - `PrimaryColor`: Matches `^#([0-9A-Fa-f]{6})$` (when not empty)
  - `SecondaryColor`: Matches `^#([0-9A-Fa-f]{6})$` (when not empty)
  - `LogoUrl`: Optional/nullable; MaximumLength(512); when non-empty, must be an absolute `http` or `https` URL (`IsValidUrl()`)
  - `DarkModeLogoUrl`: Optional/nullable; MaximumLength(512); when non-empty, must be an absolute `http` or `https` URL (`IsValidUrl()`)
  - `FaviconUrl`: Optional/nullable; MaximumLength(512); when non-empty, must be an absolute `http` or `https` URL (`IsValidUrl()`)
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): FluentValidation rules, `Tenant.SubdomainReserved` ("The subdomain '{Subdomain}' is reserved."), `Branding.InvalidHexFormat`
  - `401 Unauthorized` (`ProblemDetails`): Unauthenticated request
  - `403 Forbidden` (`ProblemDetails`): Missing `tenants:Manage` permission
  - `409 Conflict` (`ProblemDetails`): `Tenant.SubdomainNotUnique` ("The subdomain '{Subdomain}' is already in use.")

---

### 2. `GET /tenants/{Id}`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/GetTenant/GetTenantEndpoint.cs`
- **Endpoint:** `GetTenantEndpoint`
- **Query:** `GetTenantQuery(Guid Id)`
- **Request DTO:** `GetTenantRequest { Guid Id }`
- **Response DTO:** `TenantDto` (`Id`, `Name`, `Subdomain`, `LogoUrl`, `PrimaryColor`, `SecondaryColor`, `DarkModeLogoUrl`, `FaviconUrl`, `Status`, `CreatedAt`)
- **Success Status:** `200 OK`
- **Authorization:** `tenants:View` on `ResourceArn.ForTenant(req.Id)` (`az:tenant:global:tenant/{id}`)
- **Error Codes & Status Mappings:**
  - `401 Unauthorized` (`ProblemDetails`): Unauthenticated request
  - `403 Forbidden` (`ProblemDetails`): Missing `tenants:View` permission
  - `404 Not Found` (`ProblemDetails`): `Tenant.NotFound` ("Tenant not found.")

---

### 3. `GET /tenants`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/ListTenants/ListTenantsEndpoint.cs`
- **Endpoint:** `ListTenantsEndpoint`
- **Query:** `ListTenantsQuery(string? Search = null, int Page = 1, int PerPage = 10)`
- **Request DTO:** `ListTenantsRequest { string? Q, int Page = 1, int PerPage = 10 }` (`Q` performs a case-insensitive `ILike` search)
- **Response DTO:** `PagedResult<TenantDto>`
- **Success Status:** `200 OK`
- **Authorization:** `tenants:View` on `ResourceArn.AppUrn` (`az:app:global:app`)
- **FluentValidation Rules (`ListTenantsQueryValidator`):**
  - `Search` (`Q`): MaximumLength(256)
  - `Page`: `>= 1` (`PaginationRules.ValidPage()`)
  - `PerPage`: InclusiveBetween `1` and `100` (`PaginationRules.ValidPerPage()`)
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): FluentValidation rules (`Search` too long, invalid `Page` or `PerPage`)
  - `401 Unauthorized` (`ProblemDetails`): Unauthenticated request
  - `403 Forbidden` (`ProblemDetails`): Missing `tenants:View` permission

---

### 4. `GET /tenants/lookup`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/LookupTenant/LookupTenantEndpoint.cs`
- **Endpoint:** `LookupTenantEndpoint`
- **Query:** `GetTenantBySubdomainQuery(string? Subdomain)`
- **Request DTO:** `LookupTenantRequest { string? Subdomain }`
- **Response DTO:** `LookupTenantResponse(Guid Id, string Subdomain, string Name, string Status, LookupTenantBranding Branding)` (additive `Status` field; returns `200 OK` for `Active` and `Suspended` academies)
- **Success Status:** `200 OK` (with `Cache-Control: public, max-age=300, s-maxage=86400, stale-while-revalidate=86400`)
- **Authorization:** `AllowAnonymous()`
- **FluentValidation Rules (`GetTenantBySubdomainQueryValidator`):**
  - `Subdomain`: NotEmpty, MaximumLength(64), normalized to lowercase, matches `^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$` (lowercase letters, digits, and interior hyphens only; no leading or trailing hyphens)
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): FluentValidation rules (missing, oversized, or invalid `Subdomain`)
  - `404 Not Found` (`ProblemDetails`): `Tenant.NotFound` ("No academy found for subdomain '{Subdomain}'.") — also returned for `Deactivated` and soft-deleted academies

---

### 5. `PUT /tenants/{Id}`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/UpdateTenant/UpdateTenantEndpoint.cs`
- **Endpoint:** `UpdateTenantEndpoint`
- **Command:** `UpdateTenantCommand(Guid Id, string Name, string? PrimaryColor, string? SecondaryColor, string? LogoUrl, string? DarkModeLogoUrl, string? FaviconUrl)`
- **Request DTO:** `UpdateTenantRequest { Guid Id, string Name, string? PrimaryColor, string? SecondaryColor, string? LogoUrl, string? DarkModeLogoUrl, string? FaviconUrl }`
- **Response DTO:** None (`Send.NoContentAsync`)
- **Success Status:** `204 NoContent`
- **Authorization:** `tenants:Manage` on `ResourceArn.ForTenant(req.Id)` (`az:tenant:global:tenant/{id}`)
- **FluentValidation Rules (`UpdateTenantCommandValidator`):**
  - `Id`: NotEmpty
  - `Name`: NotEmpty, MaximumLength(256)
  - `PrimaryColor`: Matches `^#([0-9A-Fa-f]{6})$` (when not empty)
  - `SecondaryColor`: Matches `^#([0-9A-Fa-f]{6})$` (when not empty)
  - `LogoUrl`: Optional/nullable; MaximumLength(512); when non-empty, must be an absolute `http` or `https` URL (`IsValidUrl()`)
  - `DarkModeLogoUrl`: Optional/nullable; MaximumLength(512); when non-empty, must be an absolute `http` or `https` URL (`IsValidUrl()`)
  - `FaviconUrl`: Optional/nullable; MaximumLength(512); when non-empty, must be an absolute `http` or `https` URL (`IsValidUrl()`)
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): FluentValidation rules, `Branding.InvalidHexFormat`
  - `401 Unauthorized` (`ProblemDetails`): Unauthenticated request
  - `403 Forbidden` (`ProblemDetails`): Missing `tenants:Manage` permission
  - `404 Not Found` (`ProblemDetails`): `Tenant.NotFound` ("Tenant not found.")
  - `409 Conflict` (`ProblemDetails`): `Tenant.Deactivated` ("Cannot update a deactivated tenant." / "Cannot update branding of a deactivated tenant.")

---

### 6. `PATCH /tenants/{Id}/suspend`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/SuspendTenant/SuspendTenantEndpoint.cs`
- **Endpoint:** `SuspendTenantEndpoint`
- **Command:** `SuspendTenantCommand(Guid Id)`
- **Request DTO:** `SuspendTenantRequest { Guid Id }`
- **Response DTO:** None (`Send.NoContentAsync`)
- **Success Status:** `204 NoContent` (transitions an `Active` academy to `Suspended` without deleting its data or branding)
- **Authorization:** `tenants:Manage` on `ResourceArn.ForTenant(req.Id)` (`az:tenant:global:tenant/{id}`)
- **Error Codes & Status Mappings:**
  - `401 Unauthorized` (`ProblemDetails`): Unauthenticated request
  - `403 Forbidden` (`ProblemDetails`): Missing `tenants:Manage` permission
  - `404 Not Found` (`ProblemDetails`): `Tenant.NotFound` ("Tenant not found.")
  - `409 Conflict` (`ProblemDetails`): `Tenant.AlreadySuspended` ("Tenant is already suspended."), `Tenant.Deactivated` ("Cannot suspend a deactivated tenant.")

---

### 7. `PATCH /tenants/{Id}/activate`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/ActivateTenant/ActivateTenantEndpoint.cs`
- **Endpoint:** `ActivateTenantEndpoint`
- **Command:** `ActivateTenantCommand(Guid Id)`
- **Request DTO:** `ActivateTenantRequest { Guid Id }`
- **Response DTO:** None (`Send.NoContentAsync`)
- **Success Status:** `204 NoContent` (transitions a `Suspended` academy back to `Active`)
- **Authorization:** `tenants:Manage` on `ResourceArn.ForTenant(req.Id)` (`az:tenant:global:tenant/{id}`)
- **Error Codes & Status Mappings:**
  - `401 Unauthorized` (`ProblemDetails`): Unauthenticated request
  - `403 Forbidden` (`ProblemDetails`): Missing `tenants:Manage` permission
  - `404 Not Found` (`ProblemDetails`): `Tenant.NotFound` ("Tenant not found.")
  - `409 Conflict` (`ProblemDetails`): `Tenant.AlreadyActive` ("Tenant is already active."), `Tenant.Deactivated` ("Cannot activate a deactivated tenant.")

---

### 8. `PATCH /tenants/{Id}/deactivate`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/DeactivateTenant/DeactivateTenantEndpoint.cs`
- **Endpoint:** `DeactivateTenantEndpoint`
- **Command:** `DeactivateTenantCommand(Guid Id)`
- **Request DTO:** `DeactivateTenantRequest { Guid Id }`
- **Response DTO:** None (`Send.NoContentAsync`)
- **Success Status:** `204 NoContent` (soft-deletes and permanently transitions `Status` to `Deactivated`; `Subdomain` remains permanently reserved — identical semantics to `DELETE /tenants/{Id}`)
- **Authorization:** `tenants:Manage` on `ResourceArn.ForTenant(req.Id)` (`az:tenant:global:tenant/{id}`)
- **Error Codes & Status Mappings:**
  - `401 Unauthorized` (`ProblemDetails`): Unauthenticated request
  - `403 Forbidden` (`ProblemDetails`): Missing `tenants:Manage` permission
  - `404 Not Found` (`ProblemDetails`): `Tenant.NotFound` ("Tenant not found.")
  - `409 Conflict` (`ProblemDetails`): `Tenant.AlreadyDeactivated` ("Tenant is already deactivated.")

---

### 9. `DELETE /tenants/{Id}`
- **File:** `src/alphazero-api/Modules/Tenants/Presentation/Endpoints/DeleteTenant/DeleteTenantEndpoint.cs`
- **Endpoint:** `DeleteTenantEndpoint`
- **Command:** `DeleteTenantCommand(Guid Id)`
- **Request DTO:** `DeleteTenantRequest { Guid Id }`
- **Response DTO:** None (`Send.NoContentAsync`)
- **Success Status:** `204 NoContent` (soft-deletes the academy and transitions `Status` to `Deactivated`; `Subdomain` remains permanently reserved)
- **Authorization:** `tenants:Manage` on `ResourceArn.ForTenant(req.Id)` (`az:tenant:global:tenant/{id}`)
- **Error Codes & Status Mappings:**
  - `401 Unauthorized` (`ProblemDetails`): Unauthenticated request
  - `403 Forbidden` (`ProblemDetails`): Missing `tenants:Manage` permission
  - `404 Not Found` (`ProblemDetails`): `Tenant.NotFound` ("Tenant not found.")
  - `409 Conflict` (`ProblemDetails`): `Tenant.AlreadyDeactivated` ("Tenant is already deactivated.")
