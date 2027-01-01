# Identity Module — HTTP Endpoints

Source of truth: `src/alphazero-api/Modules/Identity/Presentation` (verified against current source). The Identity module exposes **19 endpoints** across Auth, Devices, Principals, and Managed Policies.

## Conventions

- **Route prefix:** All Identity routes start with `/identity`.
- **Authentication:** FastEndpoints requires authentication by default; only endpoints calling `AllowAnonymous()` are public. Global JWT bearer validation accepts both the external IDP authority/audience and the internal issuer/audience (`Program.cs`).
- **Authorization:** Endpoints using `AccessControl(...)` require the IAM permission checked against the resolved resource ARN by `IAMPreprocessor` / `IPolicyEvaluatorService`. Tenant-scoped endpoints use `ResourceArn.ForTenant(tenantId)` (`az:tenant:{tenantId}:tenants/tenant/{tenantId}`) with the tenant taken from the authenticated token; managed-policy endpoints use the global app ARN `ResourceArn.AppUrn` (`az:platform:global:platform/root`).
- **Errors:** Domain/validation failures are returned via `SendErrorResponseAsync` using the unified body `{ "status": <code>, "title": <code-or-Request.Failed>, "errors": [{ "code", "description", "type", "metadata" }] }`. Status mapping: Validation/Failure → 400, Conflict → 409, NotFound → 404, Unauthorized → 401, Forbidden → 403, Unexpected → 500; multiple errors → 400.
- **Feature flags:** None of these endpoints is feature-flagged or conditionally mapped; all are discovered from the Identity Presentation assembly. Module-wide, `Testing:BypassIAM=true` swaps `IAMPreprocessor` for `IAMDevPreprocessor` (skips permission evaluation) in `Program.cs`.
- **IDP vs internal tokens:** `POST /identity/auth/exchange-tenant-token` expects an authenticated external IDP JWT with a `sub` claim (and optional `name`); internal tenant-user/principal JWTs are issued by the auth endpoints and consumed by the other endpoints. Global/TenantUser authentication (including password management for students and staff) is owned by Keycloak; Identity's password surface is limited to local non-managed `PrincipalType.User` principals via `POST /identity/users/{userId}/reset-password`.
- **Enums:**
  - `DevicePlatform`: `Web`, `Android`, `Ios`
  - `PrincipalType`: `User`, `Role`

## Quick Reference

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/identity/auth/login-principal` | Anonymous | Authenticate a principal with username/password |
| POST | `/identity/auth/exchange-tenant-token` | Authenticated external IDP JWT (`sub`) | Exchange IDP token for a tenant-scoped token; JIT user/device provisioning |
| POST | `/identity/users/{userId}/reset-password` | `identity:ManagePrincipals` (tenant) | Reset password for a local non-managed `PrincipalType.User` principal |
| GET | `/identity/users/devices` | Authenticated `TenantUser` | List the caller's own registered devices |
| POST | `/identity/users/devices` | Authenticated `TenantUser` | Register a device public key |
| POST | `/identity/users/devices/main` | Authenticated `TenantUser` | Set the user's main device (90-day cooldown) |
| POST | `/identity/users/{tenantUserId}/devices/reset-main` | `identity:ManagePrincipals` (tenant) | Clear the 90-day main-device switch cooldown for recovery |
| GET | `/identity/principals` | `identity:ManagePrincipals` (tenant) | List tenant principals with filtering and pagination |
| POST | `/identity/principals` | `identity:ManagePrincipals` (tenant) | Create a principal (one-step optional `managedPolicyIds` / `inlinePolicies`, scope-guarded via `IPermissionEvaluator`) |
| DELETE | `/identity/principals/{PrincipalId}` | `identity:ManagePrincipals` (tenant) | Soft-delete a principal |
| GET | `/identity/principals/{PrincipalId}` | `identity:ManagePrincipals` (tenant) | Get principal details |
| GET | `/identity/principals/{PrincipalId}/policies` | `identity:ManagePrincipals` (tenant) | Get inline and managed policies for a principal |
| POST | `/identity/principals/{PrincipalId}/policies/inline` | `identity:ManagePrincipals` (tenant) | Attach an inline policy (scope-guarded) |
| DELETE | `/identity/principals/{PrincipalId}/policies/inline/{PolicyId}` | `identity:ManagePrincipals` (tenant) | Detach an inline policy |
| POST | `/identity/principals/{PrincipalId}/policies/managed/{ManagedPolicyId}` | `identity:ManagePrincipals` (tenant) | Attach a managed policy (blocks `Platform` policies for tenant callers) |
| DELETE | `/identity/principals/{PrincipalId}/policies/managed/{ManagedPolicyId}` | `identity:ManagePrincipals` (tenant) | Detach a managed policy |
| GET | `/identity/policies/managed` | `identity:ManagePrincipals` (tenant) OR `identity:ManagePolicies` (global app ARN) | List managed policies (`TenantAssignable` only for tenant callers; all for platform callers) |
| POST | `/identity/policies/managed` | `identity:ManagePolicies` (global app ARN) | Create a managed policy (explicit `Classification`) |
| DELETE | `/identity/policies/managed/{PolicyId}` | `identity:ManagePolicies` (global app ARN) | Delete a managed policy |

---

## Auth

> **Removed endpoint:** `POST /identity/auth/register-student` was removed from the MVP surface (ADR-0017 D1.3). All student onboarding uses Keycloak + `POST /identity/auth/exchange-tenant-token`.

### POST `/identity/auth/login-principal`

- **Endpoint:** `LoginPrincipalEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Auth/Commands/LoginPrincipal/LoginPrincipal.cs`
- **Purpose:** Authenticates a non-managed principal by username/password in a tenant and issues an internal principal-scoped JWT.
- **Auth:** Anonymous (`AllowAnonymous()`).
- **Request body (`LoginPrincipalRequest`):**
  - `tenantId: Guid`
  - `username: string`
  - `password: string`
  - (No FluentValidation validator is defined for `LoginPrincipalCommand`.)
- **Success:** `200 OK` — `TokenResponse { token: string, tenantUserId: Guid, deviceId: Guid? }`; for principals `tenantUserId` is the principal ID and `deviceId` is `null`.
- **Errors:**
  - `401` `Auth.NotFoundCredentials` (username not found in tenant), `Auth.InvalidCredentials` (wrong password), `Principal.Deleted`
  - `403` `Auth.ManagedPrincipal` (managed principals cannot log in with password), `Tenant.Suspended` (academy is suspended)
  - `404` `Tenant.NotFound` (tenant not found or deactivated)
- **Conditional:** No.

### POST `/identity/auth/exchange-tenant-token`

- **Endpoint:** `LoginAsTenantUserEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Auth/Commands/LoginAsTenantUser/LoginAsTenantUser.cs`
- **Purpose:** Exchanges an authenticated external IDP token for a tenant-scoped user JWT. Just-in-time creates the `TenantUser`, reuses or registers the device identified by `PublicKey`, auto-sets the first device as main, **idempotently assigns the baseline `Student` role (`StudentAccess`) at `ResourceArn.ForTenant(tenantId)` (`az:tenant:{tid}:tenant/{tid}`)**, and returns a tenant token. Preserves the D1.7 tenant lifecycle check (`EnsureActiveAsync`).
- **Auth:** Authenticated (FastEndpoints default authorization; expected external IDP Cognito/Keycloak JWT). `IAMPreprocessor` explicitly allows non-GUID external IDP `sub` claims on endpoints without an `AccessControl` requirement. Handler reads `sub` (required; missing returns 403) and `name` (fallback `"User"`) claims. The incoming request fields are body inputs, not identity claims.
- **Request body (`LoginAsTenantUserRequest`):**
  - `tenantId: Guid`
  - `publicKey: string` (required, non-empty/non-whitespace device key)
  - `deviceName: string` (defaults to `"Unknown Device"`)
  - `platform: string` (defaults to `""`; must be a `DevicePlatform` enum name: `Web` / `Android` / `Ios`, case-insensitive)
- **Success:** `200 OK` — `TokenResponse { token: string, tenantUserId: Guid, deviceId: Guid? }` (device ID populated).
- **Errors:**
  - `400` validation failure (`PublicKey` empty/whitespace, `Platform` not a valid `DevicePlatform`; also user/device domain validation errors)
  - `401` unauthenticated / missing or invalid token
  - `403` missing `sub` claim or `Tenant.Suspended`
  - `404` `Tenant.NotFound` (unknown or deactivated tenant)
  - `409` `Device.Exists` / domain conflict if applicable via error envelope
- **Conditional:** No.

---

## Users / Devices

### POST `/identity/users/{userId}/reset-password`

- **Endpoint:** `ResetPrincipalPasswordEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Users/Commands/ResetPrincipalPassword/ResetPrincipalPassword.cs`
- **Purpose:** Resets the password of a local non-managed **user principal** (`PrincipalType.User`) only, emitting a structured audit log recording actor ID, target principal ID, tenant ID, and UTC timestamp (never logging the plaintext password).
- **Auth:** `identity:ManagePrincipals` on `ResourceArn.ForTenant(tenantId)` (platform actors via `az:*:*:*`, bounded by `IPermissionEvaluator` so the target `PrincipalScope` cannot exceed the caller's scope).
- **Request inputs:**
  - route `userId: Guid` (required, NotEmpty)
  - body `newPassword: string` (required, NotEmpty, min 8)
- **Success:** `204 No Content`.
- **Errors:**
  - `400` validation failure (`userId` empty, `newPassword` empty or < 8 chars)
  - `401` unauthenticated / `Tenant.NotFound`
  - `403` missing `identity:ManagePrincipals`, `Principal.GlobalProtected`, or target exceeds caller `PrincipalScope` (`Identity.Scope.Exceeded` / `Identity.Scope.Required`)
  - `404` `Principal.NotFound` (missing or belongs to another tenant)
  - `409` `Principal.ManagedOrRole` (target is `PrincipalType.Role` or `IsManaged == true`)
- **Conditional:** No.
- **Scope boundary (ADR-0016 P1):**
  - Managed `PrincipalType.Role` principals and managed `User` principals (`PrincipalScope == null`) have no password credentials and are rejected (`409`).
  - Global/TenantUser authentication is managed by **Keycloak**, so there is **no** TenantUser password-reset endpoint in Identity. Support-driven password resets for Keycloak-managed users belong in Keycloak, not in this endpoint.

### GET `/identity/users/devices`

- **Endpoint:** `GetUserDevicesEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Users/Devices/GetUserDevicesEndpoint.cs`
- **Purpose:** Returns only the authenticated caller's own registered devices and indicates which is the current main device.
- **Auth:** Authenticated `TenantUser` (`auth_method == TenantUser`, otherwise `403`). Handler parses `sub` with `Guid.TryParse` (missing or malformed GUID → `401`).
- **Success:** `200 OK` — `UserDeviceDto[]` where `UserDeviceDto { id: Guid, deviceName: string, platform: DevicePlatform, registeredAt: DateTime, isMainDevice: bool }`.
- **Errors:**
  - `401` unauthenticated / missing or malformed `sub` GUID
  - `403` non-`TenantUser` token
  - `404` `User.NotFound`
- **Conditional:** No.

### POST `/identity/users/devices`

- **Endpoint:** `RegisterDeviceEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Users/Devices/RegisterDeviceEndpoint.cs`
- **Purpose:** Registers a new device/public key for the authenticated tenant user and caches the device public key.
- **Auth:** Authenticated `TenantUser` (`auth_method == TenantUser`, otherwise `403`). Handler parses `sub` with `Guid.TryParse` (missing or malformed GUID → `401`).
- **Request body (`RegisterDeviceRequest`):**
  - `deviceName: string` (required, NotEmpty, max 100)
  - `platform: string` (required, NotEmpty, `DevicePlatform` name: `Web` / `Android` / `Ios`, case-insensitive)
  - `publicKey: string` (required, NotEmpty)
- **Success:** `200 OK` — `RegisterDeviceResponse { deviceId: Guid }`.
- **Errors:**
  - `400` validation failures
  - `401` unauthenticated / missing or malformed `sub` GUID
  - `403` non-`TenantUser` token
  - `404` `User.NotFound`
  - `409` `Device.Exists` (same public key already registered)
- **Conditional:** No.

### POST `/identity/users/devices/main`

- **Endpoint:** `SetMainDeviceEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Users/Devices/SetMainDeviceEndpoint.cs`
- **Purpose:** Sets one of the authenticated user's registered devices as their primary device (subject to the 90-day switch cooldown in the domain).
- **Auth:** Authenticated `TenantUser` (`auth_method == TenantUser`, otherwise `403`). Handler parses `sub` with `Guid.TryParse` (missing or malformed GUID → `401`).
- **Request body (`SetMainDeviceRequest`):**
  - `deviceId: Guid`
  - (No FluentValidation validator for `SetMainDeviceCommand`; an empty/unknown ID falls through to `Device.NotFound`.)
- **Success:** `204 No Content`.
- **Errors:**
  - `400` `Device.Cooldown` (cannot switch main device more than once every 90 days)
  - `401` unauthenticated / missing or malformed `sub` GUID
  - `403` non-`TenantUser` token
  - `404` `User.NotFound`, `Device.NotFound`
- **Stale `main_device_id` claim note (ADR-0018 D3.5):** Switching the main device does **not** trigger a backend DB re-lookup when reading `main_device_id` from an existing JWT. The BFF/frontend should offer a refresh/re-login action that clears the current session and re-exchanges the token so a new JWT with the updated `main_device_id` claim is issued.
- **Conditional:** No.

### POST `/identity/users/{tenantUserId}/devices/reset-main`

- **Endpoint:** `ResetMainDeviceEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Users/Devices/ResetMainDeviceEndpoint.cs`
- **Purpose:** Clears the 90-day main-device switch cooldown (`LastMainDeviceSwitchDate = null`) for a tenant user within the caller's tenant (lost-phone recovery). Emits a structured audit log with actor ID, target tenant user ID, tenant ID, and UTC timestamp.
- **Auth:** `identity:ManagePrincipals` on `ResourceArn.ForTenant(tenantId)`.
- **Request inputs:** route `tenantUserId: Guid` (required, NotEmpty).
- **Success:** `204 No Content`.
- **Errors:**
  - `400` validation failure (`tenantUserId` empty)
  - `401` unauthenticated / `Tenant.NotFound`
  - `403` missing `identity:ManagePrincipals`
  - `404` `User.NotFound` (missing or belongs to another tenant)
- **Conditional:** No.

---

## Principals

All principal endpoints require the `identity:ManagePrincipals` permission, evaluated against `ResourceArn.ForTenant(tenantId)` derived from the authenticated token's tenant (global platform operators with `tid == Guid.Empty` supply the target tenant via `X-TenantId`). Every principal-by-id read/write/policy handler enforces tenant ownership (`404 Principal.NotFound` for cross-tenant IDs) and protects global principals from non-platform mutation (`403 Principal.GlobalProtected`; `DeletePrincipal` returns `400 Principal.GlobalProtected`).

### GET `/identity/principals`

- **Endpoint:** `ListPrincipalsEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Queries/ListPrincipals/ListPrincipals.cs`
- **Purpose:** Lists IAM principals belonging to the current tenant with optional search, type, and soft-delete filters.
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Query parameters:**
  - `search?: string` (max 100; case-insensitive substring match on `username` or `name`)
  - `principalType?: string` (`User` or `Role`, case-insensitive)
  - `includeDeleted: bool` (default `false`)
  - `page: int` (default `1`, min `1`)
  - `perPage: int` (default `25`, range `1..100`)
- **Success:** `200 OK` — `PagedResult<PrincipalDto>`, where `PrincipalDto { id: Guid, username: string, name: string, principalType: PrincipalType, principalScopeUrn: string?, isDeleted: bool }`.
- **Errors:**
  - `400` validation failures (invalid paging bounds, invalid `principalType`, `search` > 100 chars)
  - `401` `Tenant.NotFound`
  - `403` missing permission
- **Conditional:** No.

### POST `/identity/principals`

- **Endpoint:** `CreatePrincipalEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Commands/CreatePrincipal/CreatePrincipal.cs`
- **Purpose:** Creates an IAM principal (User or Role) within the current tenant, with optional scope, hashed password, and atomic one-step attachment of managed and/or inline policies. Rejects `PrincipalType.User` with `principalScope == null` (un-loginable managed principal, ADR-0022). Validates every managed policy (existence + classification) and every inline statement against `ManagePrincipalsPermissionEvaluator` before persisting in a single DB transaction.
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Request body (`CreatePrincipalRequest`):**
  - `username: string` (required, NotEmpty; uniqueness checked in tenant)
  - `password: string` (required, NotEmpty, min 8)
  - `principalType: string` (required, `PrincipalType` name: `User` or `Role`, case-insensitive)
  - `principalScope: string?` (required for `PrincipalType.User`; validated as a `ResourcePattern`, e.g. `az:*:{tenantId}:courses/course/{courseId}/*`; invalid format → 400; exceeding caller scope → 403)
  - `name: string` (required, NotEmpty, max 200)
  - `managedPolicyIds: Guid[]?` (optional; each policy must exist and satisfy classification checks for the caller)
  - `inlinePolicies: InlinePolicyInput[]?` (optional; AWS-style `{ name, statements[] }` validated against caller scope before commit)
- **Success:** `201 Created` — `CreatePrincipalResponse { id: Guid }`, with `Location: /identity/principals/{id}`.
- **Errors:**
  - `400` validation failures / invalid `PrincipalScope` pattern / `PrincipalType.User` missing `principalScope`
  - `401` `Tenant.NotFound`
  - `403` missing `identity:ManagePrincipals` / `Identity.Scope.Required` / `Identity.Scope.Exceeded` / `Identity.Policy.PlatformNotAllowed`
  - `404` `ManagedPolicy.NotFound` (when an entry in `managedPolicyIds` does not exist)
  - `409` `Principal.DuplicateUsername`
- **Conditional:** No.

### DELETE `/identity/principals/{PrincipalId}`

- **Endpoint:** `DeletePrincipalEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Commands/DeletePrincipal/DeletePrincipal.cs`
- **Purpose:** Soft-deletes (`IsDeleted = true`) a tenant principal; global principals are protected.
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Request inputs:** route `PrincipalId: Guid` (NotEmpty).
- **Success:** `204 No Content` (already-deleted principal is idempotent and returns 204).
- **Errors:**
  - `400` validation failure or `Principal.GlobalProtected`
  - `401` `Tenant.NotFound`
  - `403` missing permission
  - `404` `Principal.NotFound` (not found or belongs to another tenant)
- **Conditional:** No.

### GET `/identity/principals/{PrincipalId}`

- **Endpoint:** `GetPrincipalByIdEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Queries/GetPrincipalById/GetPrincipalById.cs`
- **Purpose:** Retrieves principal details including soft-delete status; global principals are visible, tenant principals are filtered to the caller's tenant.
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Request inputs:** route `PrincipalId: Guid`.
- **Success:** `200 OK` — `PrincipalDetailsDto { id: Guid, username: string, name: string, principalType: PrincipalType, principalScopeUrn: string?, tenantId: Guid, isDeleted: bool }`.
- **Errors:**
  - `401` `Tenant.NotFound`
  - `403` missing permission
  - `404` `Principal.NotFound`
- **Conditional:** No.

### GET `/identity/principals/{PrincipalId}/policies`

- **Endpoint:** `GetPrincipalPoliciesEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Queries/GetPrincipalPolicies/GetPrincipalPolicies.cs`
- **Purpose:** Returns both inline and attached managed policies for a principal.
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Request inputs:** route `PrincipalId: Guid`.
- **Success:** `200 OK` — `PrincipalPoliciesDto { principalId: Guid, inlinePolicies: PolicyDto[], managedPolicies: ManagedPolicyDto[] }`, where `PolicyDto { id: Guid, name: string, statements: PolicyStatement[] }` and `ManagedPolicyDto { id: Guid, name: string, statements: ManagedPolicyStatement[] }`.
- **Errors:**
  - `401` handler `Tenant.NotFound` if tenant context missing
  - `403` missing permission
  - `404` `Principal.NotFound`
- **Conditional:** No.

### POST `/identity/principals/{PrincipalId}/policies/inline`

- **Endpoint:** `AttachInlinePolicyEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Commands/AttachInlinePolicy/AttachInlinePolicy.cs`
- **Purpose:** Creates and attaches a tenant-owned inline policy with statements to a principal. Enforces tenant ownership, global-principal protection, and invokes `IPermissionEvaluator` to reject any statement resource exceeding the caller's scope (`403`).
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Request inputs:**
  - route `PrincipalId: Guid` (NotEmpty)
  - body `policyName: string` (required, NotEmpty, max 100)
  - body `statements: PolicyStatement[]` (required, NotEmpty)
- **Success:** `204 No Content`.
- **Errors:**
  - `400` validation failures / malformed statement
  - `401` `Tenant.NotFound`
  - `403` missing permission / `Principal.GlobalProtected` / `Identity.Scope.Required` / `Identity.Scope.Exceeded`
  - `404` `Principal.NotFound` (missing or cross-tenant)
  - `409` `Policy.Conflict` (duplicate statement `Sid` in the policy)
- **Conditional:** No.

### DELETE `/identity/principals/{PrincipalId}/policies/inline/{PolicyId}`

- **Endpoint:** `DetachInlinePolicyEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Commands/DetachInlinePolicy/DetachInlinePolicy.cs`
- **Purpose:** Removes an inline policy from a principal by policy ID. Enforces tenant ownership and protects global principals from non-platform mutation.
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Request inputs:** route `PrincipalId: Guid`, route `PolicyId: Guid` (both NotEmpty).
- **Success:** `204 No Content` (detaching a non-existent policy ID is a no-op returning 204).
- **Errors:**
  - `400` validation failures
  - `401` `Tenant.NotFound`
  - `403` missing permission / `Principal.GlobalProtected`
  - `404` `Principal.NotFound` (missing or cross-tenant)
- **Conditional:** No.

### POST `/identity/principals/{PrincipalId}/policies/managed/{ManagedPolicyId}`

- **Endpoint:** `AttachManagedPolicyEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Commands/AttachManagedPolicy/AttachManagedPolicy.cs`
- **Purpose:** Attaches an existing managed policy to a principal. Enforces tenant ownership, global-principal protection, and invokes `IPermissionEvaluator` to reject `Platform`-classified policies (`SuperAdminAccess`, `TenantsManagerAccess`, `PlatformFinanceAccess`, `AppSupportAccess`) for tenant-scoped callers (`403`).
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Request inputs:** route `PrincipalId: Guid`, route `ManagedPolicyId: Guid` (both NotEmpty; no body).
- **Success:** `204 No Content`.
- **Errors:**
  - `400` validation failures
  - `401` `Tenant.NotFound`
  - `403` missing permission / `Principal.GlobalProtected` / `Identity.Policy.PlatformNotAllowed` / `Identity.Scope.Required`
  - `404` `Principal.NotFound` (missing or cross-tenant) or `ManagedPolicy.NotFound`
- **Conditional:** No.

### DELETE `/identity/principals/{PrincipalId}/policies/managed/{ManagedPolicyId}`

- **Endpoint:** `DetachManagedPolicyEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Principals/Commands/DetachManagedPolicy/DetachManagedPolicy.cs`
- **Purpose:** Removes a managed policy association from a principal. Enforces tenant ownership and protects global principals from non-platform mutation.
- **Auth:** `identity:ManagePrincipals` on tenant ARN.
- **Request inputs:** route `PrincipalId: Guid`, route `ManagedPolicyId: Guid` (both NotEmpty; no body).
- **Success:** `204 No Content`.
- **Errors:**
  - `400` validation failures
  - `401` `Tenant.NotFound`
  - `403` missing permission / `Principal.GlobalProtected`
  - `404` `Principal.NotFound` (missing or cross-tenant)
- **Conditional:** No.

> **Removed stub:** `GET /identity/resources/{ResourceType}/{ResourceId}/principals` was removed from the MVP surface (ADR-0018 D3.5; the repository previously returned `[]`).

---

## Production Platform Operator Bootstrap

Per ADR-0017 D1.1, development seeds the `SuperAdmin` user only when `IsDevelopment()` is true. In non-Development environments, configure a non-managed `PrincipalType.User` platform operator (`az:*:*:*`) via environment variables / configuration (never hardcoded):

- `Identity:BootstrapOperator:Username` (required)
- `Identity:BootstrapOperator:Password` (required, min 8 characters)
- `Identity:BootstrapOperator:Name` (optional, default `"Platform Operator"`)
- `Identity:BootstrapOperator:PolicyName` (optional, `"SuperAdminAccess"` or `"TenantsManagerAccess"`, default `"SuperAdminAccess"`)

The bootstrap operator is upserted idempotently on startup via `IdentitySeedReader.SeedAsync(...)`. After authenticating with `POST /identity/auth/login-principal` (`tenantId: 00000000-0000-0000-0000-000000000000`), the operator creates each academy's initial `TenantAdmin` principal by supplying `X-TenantId: <academyId>` on `POST /identity/principals` and attaching `TenantAdminAccess`.

---

## Managed Policies

Managed policy write endpoints require `identity:ManagePolicies` evaluated against the global application ARN (`ResourceArn.AppUrn` = `az:platform:global:platform/root`), not a tenant ARN. `GET /identity/policies/managed` accepts either `identity:ManagePrincipals` on `ResourceArn.ForTenant(tenantId)` or `identity:ManagePolicies` on `ResourceArn.AppUrn`.

### GET `/identity/policies/managed`

- **Endpoint:** `ListManagedPoliciesEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Policies/Queries/ListManagedPolicies/ListManagedPolicies.cs`
- **Purpose:** Lists managed policies for onboarding discovery (ADR-0022). Returns `TenantAssignable` policies only for tenant-scoped callers, and all policies (including `Platform`) for platform callers.
- **Auth:** `AccessControlAny` — `identity:ManagePrincipals` on `ResourceArn.ForTenant(tenantId)` OR `identity:ManagePolicies` on `ResourceArn.AppUrn` (tenant-scoped callers); `identity:ManagePolicies` on `ResourceArn.AppUrn` (platform callers).
- **Success:** `200 OK` — `ManagedPolicyDto[]`.
- **Errors:**
  - `401` unauthenticated
  - `403` missing `identity:ManagePrincipals` and `identity:ManagePolicies`
- **Conditional:** No.

### POST `/identity/policies/managed`

- **Endpoint:** `CreateManagedPolicyEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Policies/Commands/CreateManagedPolicy/CreateManagedPolicy.cs`
- **Purpose:** Creates a reusable managed IAM policy from permission statements with an explicit classification. Rejects `Platform`-scoped actions inside `TenantAssignable` policies.
- **Auth:** `identity:ManagePolicies` on `ResourceArn.AppUrn`.
- **Request body (`CreateManagedPolicyRequest`):**
  - `name: string` (required, NotEmpty, max 100; must be unique)
  - `statements: ManagedPolicyStatement[]` (required, NotEmpty)
  - `classification: ManagedPolicyClassification` (defaults to `TenantAssignable`)
- **Success:** `201 Created` — `CreateManagedPolicyResponse { id: Guid }`, with `Location: /identity/policies/managed/{id}`.
- **Errors:**
  - `400` validation failures (including `Platform`-scoped actions inside `TenantAssignable` policies)
  - `403` missing permission
  - `409` `ManagedPolicy.DuplicateName`
- **Conditional:** No.

### DELETE `/identity/policies/managed/{PolicyId}`

- **Endpoint:** `DeleteManagedPolicyEndpoint` — `src/alphazero-api/Modules/Identity/Presentation/Policies/Commands/DeleteManagedPolicy/DeleteManagedPolicy.cs`
- **Purpose:** Permanently deletes a managed policy.
- **Auth:** `identity:ManagePolicies` on `ResourceArn.AppUrn`.
- **Request inputs:** route `PolicyId: Guid` (NotEmpty).
- **Success:** `204 No Content`.
- **Errors:**
  - `400` validation failures
  - `403` missing permission
  - `404` `ManagedPolicy.NotFound`
- **Conditional:** No.

---

## Shared Statement Shapes

- **`PolicyStatement`** (inline policy statement): `{ sid: string, actions: string[], effect: bool, resources: string[], condition?: IConditionNode }`
  - `effect`: `true` = Allow, `false` = Deny.
  - `resources`: list of `ResourcePattern` values serialized as ARN pattern strings (e.g. `az:...`), validated on deserialization.
  - `condition`: optional condition tree; JSON nodes require a `type` (`ConditionType`: `And`, `Or`, `Not`, `Statement`, `Reference`) and use `ConditionNode` / `AndNode` / `OrNode` / `NotNode` / `ConditionReferenceNode` fields.
- **`ManagedPolicyStatement`** (managed policy statement): `{ sid: string, actions: string[], effect: bool, condition?: IConditionNode }` (no `resources` field; managed policies are applied against a scope at evaluation time).
