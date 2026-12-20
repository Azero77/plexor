# 💳 Payments Module — Slice 4 (Stripe, Refunds & Webhooks) API Audit

This file documents the new and updated FastEndpoints added in Payments Slice 4, tracing `Endpoint -> Command/Query -> FluentValidation -> Domain/Handler -> ErrorOr -> HTTP Response`.

---

### 1. `POST /payments/webhooks/stripe`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Webhooks/ReceiveStripeWebhookEndpoint.cs`
- **Class:** `ReceiveStripeWebhookEndpoint`
- **Command:** `ReceiveProviderWebhook("stripe", Headers, RawBody)`
- **Request DTO:** Raw UTF-8 Stripe Event JSON body + `Stripe-Signature` HTTP header
- **Response DTO:** `WebhookIngestResponse(Guid EventId, bool IsNew)`
- **Success Status:** `200 OK`
- **Authorization:** `AllowAnonymous()` (verified via HMAC SHA-256 `Stripe-Signature` header & `IClock` tolerance window)
- **FluentValidation Rules:** None (`ReceiveProviderWebhook` validates envelope, signature timestamp, and UTF-8 JSON inside the handler before ingest)
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`):
    - `Webhook.Payload` ("Stripe webhook payload must be a JSON object." / "Webhook payload must be valid UTF-8 JSON.")
    - `Webhook.Envelope` / `Webhook.ProviderAccount` ("Verified webhook identity fields are invalid." / account mismatch)
  - `401 Unauthorized` (`ProblemDetails`):
    - `Webhook.MissingSignature` ("Missing Stripe-Signature header.")
    - `Webhook.StaleSignature` ("Stripe webhook signature timestamp is outside the allowed tolerance window.")
    - `Webhook.InvalidSignature` ("Stripe webhook signature verification failed.")
  - `404 Not Found` (`ProblemDetails`):
    - Stripe webhook normalizer capability unavailable.
  - `413 Payload Too Large` (`ProblemDetails`):
    - Request body exceeds the 2 MB limit.

---

### 2. `POST /payments/purchases/{PurchaseId:guid}/refund-requests`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Purchases/RequestRefundEndpoint.cs`
- **Class:** `RequestRefundEndpoint`
- **Command:** `RequestRefund(Guid TenantId, Guid UserId, Guid PurchaseId, string? Reason)`
- **Request DTO:** `RequestRefundRequest { Guid PurchaseId, string? Reason }`
- **Response DTO:** `RequestRefundResponse(Guid RefundRequestId, Guid PurchaseId, string Status)`
- **Success Status:** `200 OK`
- **Authorization:** Authenticated student (`PaymentsEndpointContext.ResolveStudentAndTenant`)
- **FluentValidation Rules (`RequestRefundValidator`):**
  - `TenantId`, `UserId`, `PurchaseId`: NotEmpty
  - `Reason`: MaximumLength(512) when not null
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): Validation rules, `RefundRequest.Identity`, `RefundRequest.Currency`, `RefundRequest.Reason`
  - `401 Unauthorized` (`ProblemDetails`): Missing/invalid student authentication or tenant context
  - `404 Not Found` (`ProblemDetails`): `Purchase.NotFound` ("Purchase was not found.")
  - `409 Conflict` (`ProblemDetails`):
    - `RefundRequest.ProviderRefundUnsupported` (provider does not implement `IRefundProvider`, e.g., ShamCash)
    - `RefundRequest.SelfServiceDisabled` (Academy `RefundWindowDays` is null or <= 0)
    - `RefundRequest.WindowExpired` (Academy `RefundWindowDays` elapsed since capture)
    - `RefundRequest.OpenDisputeExists` / `RefundRequest.AlreadyOpen` / `RefundRequest.PendingRefundExists` / `RefundRequest.NoRemainingCapacity`

---

### 3. `POST /payments/refund-requests/{RefundRequestId:guid}/cancel`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Purchases/CancelRefundRequestEndpoint.cs`
- **Class:** `CancelRefundRequestEndpoint`
- **Command:** `CancelRefundRequest(Guid TenantId, Guid UserId, Guid RefundRequestId)`
- **Request DTO:** `CancelRefundRequestRequest { Guid RefundRequestId }`
- **Response DTO:** `CancelRefundRequestResponse(Guid RefundRequestId, Guid PurchaseId, string Status)`
- **Success Status:** `200 OK`
- **Authorization:** Authenticated student (`PaymentsEndpointContext.ResolveStudentAndTenant`)
- **FluentValidation Rules (`CancelRefundRequestValidator`):**
  - `TenantId`, `UserId`, `RefundRequestId`: NotEmpty
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): Validation failures
  - `401 Unauthorized` (`ProblemDetails`): Missing student or tenant context
  - `403 Forbidden` (`ProblemDetails`): `RefundRequest.NotOwner` (same-tenant request belongs to a different student)
  - `404 Not Found` (`ProblemDetails`): `RefundRequest.NotFound` (missing or tenant mismatch)
  - `409 Conflict` (`ProblemDetails`): `RefundRequest.InvalidTransition` (already Approved, Rejected, or Cancelled)

---

### 4. `GET /payments/refund-requests/me`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Purchases/ListStudentRefundRequestsEndpoint.cs`
- **Class:** `ListStudentRefundRequestsEndpoint`
- **Query:** `ListStudentRefundRequests(Guid TenantId, Guid UserId, string? Status, int Limit = 50)`
- **Request DTO:** `ListStudentRefundRequestsRequest { string? Status, int Limit = 50 }`
- **Response DTO:** `IReadOnlyList<RefundRequestItem>`
- **Success Status:** `200 OK`
- **Authorization:** Authenticated student (`PaymentsEndpointContext.ResolveStudentAndTenant`)
- **FluentValidation Rules (`ListStudentRefundRequestsValidator`):**
  - `TenantId`, `UserId`: NotEmpty
  - `Limit`: InclusiveBetween(1, 200)
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): Validation failures or invalid status filter
  - `401 Unauthorized` (`ProblemDetails`): Missing student or tenant context

---

### 5. `GET /payments/purchases/{PurchaseId:guid}/refund-requests`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Purchases/ListStudentPurchaseRefundRequestsEndpoint.cs`
- **Class:** `ListStudentPurchaseRefundRequestsEndpoint`
- **Query:** `ListStudentPurchaseRefundRequests(Guid TenantId, Guid UserId, Guid PurchaseId)`
- **Request DTO:** `ListStudentPurchaseRefundRequestsRequest { Guid PurchaseId }`
- **Response DTO:** `IReadOnlyList<RefundRequestItem>`
- **Success Status:** `200 OK`
- **Authorization:** Authenticated student (`PaymentsEndpointContext.ResolveStudentAndTenant`)
- **FluentValidation Rules (`ListStudentPurchaseRefundRequestsValidator`):**
  - `TenantId`, `UserId`, `PurchaseId`: NotEmpty
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): Validation failures
  - `401 Unauthorized` (`ProblemDetails`): Missing student or tenant context

---

### 6. `GET /payments/refund-requests`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Finance/ListRefundRequestsEndpoint.cs`
- **Class:** `ListRefundRequestsEndpoint`
- **Query:** `ListPlatformRefundRequests(Guid? TenantId, Guid? PurchaseId, string? Status, int Limit = 50)`
- **Request DTO:** `ListRefundRequestsRequest { Guid? TenantId, Guid? PurchaseId, string? Status, int Limit = 50 }`
- **Response DTO:** `IReadOnlyList<RefundRequestItem>`
- **Success Status:** `200 OK`
- **Authorization:** `payments:IssueRefund` on `ResourceArn.AppUrn`
- **FluentValidation Rules (`ListPlatformRefundRequestsValidator`):**
  - `Limit`: InclusiveBetween(1, 200)
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): Validation failures or invalid status filter
  - `401 Unauthorized` (`ProblemDetails`): Missing or invalid authentication credentials
  - `403 Forbidden` (`ProblemDetails`): Missing `payments:IssueRefund` permission or invalid tenant scope

---

### 7. `POST /payments/refund-requests/{RefundRequestId:guid}/decide`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Finance/DecideRefundRequestEndpoint.cs`
- **Class:** `DecideRefundRequestEndpoint`
- **Command:** `DecideRefundRequest(Guid RefundRequestId, bool Approve, Guid DecidedByUserId, decimal? Amount, string? ReasonCode, bool RevokeAccess, string? DecisionNotes)`
- **Request DTO:** `DecideRefundRequestHttpRequest { Guid RefundRequestId, bool Approve, decimal? Amount, string? ReasonCode, bool RevokeAccess, string? DecisionNotes }`
- **Response DTO:** `DecideRefundRequestResult(Guid RefundRequestId, Guid PurchaseId, string RefundRequestStatus, Guid? RefundId, string? RefundStatus, string? ExternalRefundId, string? FailureCode, string? FailureReason)`
- **Success Status:** `200 OK`
- **Authorization:** `payments:IssueRefund` on `ResourceArn.AppUrn`
- **FluentValidation Rules (`DecideRefundRequestValidator`):**
  - `RefundRequestId`, `DecidedByUserId`: NotEmpty
  - `Amount`: GreaterThan(0) when specified
  - `ReasonCode`: MaximumLength(32) when specified
  - `DecisionNotes`: MaximumLength(1024) when specified
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): Validation rules, `RefundRequest.ApprovedAmount`, `Refund.Amount`, `Refund.Reason`
  - `401 Unauthorized` (`ProblemDetails`): Missing actor identity
  - `403 Forbidden` (`ProblemDetails`): Missing `payments:IssueRefund` permission or `RefundRequest.MakerChecker`
  - `404 Not Found` (`ProblemDetails`): `RefundRequest.NotFound` or `Purchase.NotFound`
  - `409 Conflict` (`ProblemDetails`): `RefundRequest.InvalidTransition`, `Refund.OpenDisputeExists`, `Refund.PendingRefundExists`, or `Refundability.ExceedsRemaining`

---

### 8. `POST /payments/purchases/{PurchaseId:guid}/refunds`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Finance/IssuePlatformRefundEndpoint.cs`
- **Class:** `IssuePlatformRefundEndpoint`
- **Command:** `IssuePlatformRefund(Guid PurchaseId, Guid IssuedByUserId, decimal? Amount, string? ReasonCode, bool RevokeAccess, string? Reason)`
- **Request DTO:** `IssuePlatformRefundHttpRequest { Guid PurchaseId, decimal? Amount, string? ReasonCode, bool RevokeAccess, string? Reason }`
- **Response DTO:** `IssueRefundResult(Guid RefundId, Guid PurchaseId, string Status, string? ExternalRefundId, string? FailureCode, string? FailureReason)`
- **Success Status:** `200 OK`
- **Authorization:** `payments:IssueRefund` on `ResourceArn.AppUrn`
- **FluentValidation Rules (`IssuePlatformRefundValidator`):**
  - `PurchaseId`, `IssuedByUserId`: NotEmpty
  - `Amount`: GreaterThan(0) when specified
  - `ReasonCode`: MaximumLength(32) when specified
  - `Reason`: MaximumLength(512) when specified
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): Validation rules, `Refund.Amount`, `Refund.Reason`, `Refund.ReasonCode`
  - `401 Unauthorized` (`ProblemDetails`): Missing actor identity
  - `403 Forbidden` (`ProblemDetails`): Missing `payments:IssueRefund` permission
  - `404 Not Found` (`ProblemDetails`): `Purchase.NotFound`
  - `409 Conflict` (`ProblemDetails`): `Refund.OpenRefundRequestExists`, `Refund.OpenDisputeExists`, `Refund.PendingRefundExists`, unsupported provider refund capability, or `Refundability.ExceedsRemaining`

---

### 9. `POST /payments/refunds/{RefundId:guid}/retry`
- **File:** `src/alphazero-api/Modules/Payments/Presentation/Endpoints/Finance/RetryRefundEndpoint.cs`
- **Class:** `RetryRefundEndpoint`
- **Command:** `RetryRefund(Guid RefundId)`
- **Request DTO:** `RetryRefundHttpRequest { Guid RefundId }`
- **Response DTO:** `IssueRefundResult(Guid RefundId, Guid PurchaseId, string Status, string? ExternalRefundId, string? FailureCode, string? FailureReason)`
- **Success Status:** `200 OK`
- **Authorization:** `payments:IssueRefund` on `ResourceArn.AppUrn`
- **FluentValidation Rules (`RetryRefundValidator`):**
  - `RefundId`: NotEmpty
- **Error Codes & Status Mappings:**
  - `400 Bad Request` (`ProblemDetails`): Validation failures
  - `401 Unauthorized` (`ProblemDetails`): Missing or invalid authentication credentials
  - `403 Forbidden` (`ProblemDetails`): Missing `payments:IssueRefund` permission
  - `404 Not Found` (`ProblemDetails`): `Refund.NotFound`
  - `409 Conflict` (`ProblemDetails`): `Refund.AlreadyFailed` (Refund already Failed)
