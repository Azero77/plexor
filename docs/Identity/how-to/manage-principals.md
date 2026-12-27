# How to Manage Principals & Policies

AlphaZero models two distinct security actors (per ADR-0017 D1.2):
- **IAM Principals (`PrincipalType.User`, non-null `PrincipalScope`)** — local staff/admin/operator accounts created via `POST /identity/principals`, authenticated via `POST /identity/auth/login-principal`, and authorized by attached managed/inline policies bounded by `PrincipalScope`.
- **Global / `TenantUser` identities (Keycloak)** — students and families who exchange an external JWT via `POST /identity/auth/exchange-tenant-token`. Managed `PrincipalType.Role` templates (`PrincipalScope == null`) are attached to `TenantUser` internally by enrollment/redemption consumers; there are no HTTP role-assignment endpoints in MVP.

## 1. Creating a Scoped Staff Principal (`User`)
Use `POST /identity/principals` with a required `password` (minimum 8 characters) and a `principalScope` that does not exceed the caller's own scope.

```bash
# Example: Creating a tenant-scoped Teacher user principal
POST /identity/principals
{
  "username": "teacher-math-101",
  "password": "ChangeMe123!",
  "name": "Math 101 Teacher",
  "principalType": "User",
  "principalScope": "az:*:<tenant-id>:*"
}
```

> Platform operators (`tid: 00000000-0000-0000-0000-000000000000`) pass `X-TenantId: <tenant-id>` to provision an academy's initial `TenantAdmin`. Tenant-scoped callers receive `403` if they attempt to supply `az:*:*:*`, `global`, or another tenant's scope.

## 2. Creating a Principal Template (`Role`)
Managed templates (`PrincipalScope: null`) cannot log in directly. The `password` field is still required by the endpoint validator.

```bash
# Example: Creating a 'CourseEditor' role template
POST /identity/principals
{
  "username": "CourseEditorTemplate",
  "password": "TemplatePassword123!",
  "name": "Course Editor",
  "principalType": "Role",
  "principalScope": null
}
```

## 3. Attaching Policies
Attach a **Managed Policy** to a principal. Tenant-scoped callers may only attach `TenantAssignable` policies (`TeacherAccess`, `CourseWorkerAccess`, `TenantSupportAccess`, etc.); attempting to attach a `Platform` policy (`SuperAdminAccess`, `TenantsManagerAccess`, `PlatformFinanceAccess`, `AppSupportAccess`) returns `403`.

```bash
# Attach the 'CourseWorkerAccess' managed policy to the principal
POST /identity/principals/{PrincipalId}/policies/managed/{ManagedPolicyId}
```

To detach a managed policy:

```bash
DELETE /identity/principals/{PrincipalId}/policies/managed/{ManagedPolicyId}
```

## 4. Granting Surgical Overrides (Inline Policies)
Inline policy statement `resources` must stay within the caller's own `PrincipalScope` (otherwise `403`).

```bash
# Grant access to a specific course within the tenant
POST /identity/principals/{PrincipalId}/policies/inline
{
  "policyName": "CourseEditException",
  "statements": [
    {
      "sid": "AllowEditCourse",
      "effect": true,
      "actions": ["courses:Edit"],
      "resources": ["az:course:<tenant-id>:course/<course-id>"]
    }
  ]
}
```

To detach an inline policy:

```bash
DELETE /identity/principals/{PrincipalId}/policies/inline/{PolicyId}
```

## 5. Listing & Soft-Deleting Principals

```bash
# List active principals with optional search, type, and soft-delete filters
GET /identity/principals?search=teacher&principalType=User&includeDeleted=false&page=1&perPage=25

# Soft-delete a tenant-owned principal (global principals are protected)
DELETE /identity/principals/{PrincipalId}
```
