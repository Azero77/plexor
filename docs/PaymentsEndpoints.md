# Payments Module — HTTP Endpoints

This document lists all HTTP endpoints exposed by the Payments module's Presentation layer (`src/alphazero-api/Modules/Payments/Presentation`). It is verified against the current endpoint source files and their request/response DTOs and validators.

- **Total endpoints:** 59
- **Module wiring:** `PaymentsModule.cs` does **not** map routes itself; it registers Payments infrastructure, migrations, consumers, the EF outbox, and `IPaymentsModule`. Endpoints are FastEndpoints classes auto-discovered by `AddFastEndpoints` in `AlphaZero.API/Program.cs` and exposed at the paths below.
- **Error envelope:** All `ErrorOr` errors are returned by `SendErrorResponseAsync` as `{ "status": number, "title": string, "errors": [{ "code", "description", "type", "metadata" }] }`. `Validation` / `Failure` / multiple errors map to `400`, `NotFound` to `404`, `Conflict` to `409`, `Unauthorized` to `401`, `Forbidden` to `403`, `Unexpected` to `500`.
- **Authorization conventions:**
  - **Student:** handler-enforced (`PaymentsEndpointContext.ResolveStudentAndTenant`) requiring a tenant-user claim (`UserId` and tenant) plus a resolved tenant. Missing identity/tenant returns `401`; tenant-claim mismatch returns `403 Tenant.Mismatch`.
  - **Staff (`AccessControl`):** checked by the global IAM preprocessor against the stated permission and resource (`ResourceArn.AppUrn` = `az:platform:global:root` for platform operations, `ResourceArn.ForTenant(tenantId)` = `az:tenant:{tenantId}:tenant/{tenantId}` for tenant-scoped operations). Actor-id endpoints additionally require a resolvable `ClaimsPrincipal` actor (`401` when missing).
  - **Managed policy alignment:** `PlatformFinanceAccess` (platform-classified) grants `payments:IssueRefund`, `payments:OpenReview`, `payments:ApproveReview`, `payments:RecordSettlement`, `payments:AdjustLedger`, `payments:RunReconciliation`, and `payments:ViewPlatformAnalytics` (assigned to distinct maker/checker principals in production; handler maker/checker checks remain mandatory). `TenantAdminAccess` includes `payments:ViewAnalytics` for tenant-scoped online revenue oversight.
  - **Analytics:** `AnalyticsEndpointAuth` requires either tenant-scoped `payments:ViewAnalytics` or platform `payments:ViewPlatformAnalytics` (and `GET /payments/analytics/transactions` additionally accepts `payments:IssueRefund`). A tenant-bound staff actor must supply a matching `TenantId`; an unbound platform actor may supply a tenant or operate platform-wide where allowed.
  - **Anonymous:** provider webhook receivers (`AllowAnonymous`); their authenticity is verified by provider signature/headers inside the application handler.
  - `Testing:BypassIAM=true` in Development/Testing skips IAM permission evaluation globally (it does not remove handler identity checks; production and missing `IHostEnvironment` fail closed).
- **Feature flags / conditions:** No endpoint has conditional route registration in Presentation. Config-driven behavior is noted per endpoint where present (`Payments:Checkout:AllowTestProviders`, provider capability registration, `Payments:Archive:*`). Provider management operations also require the provider to be registered/enabled in `Payments:EnabledProviders`, which syncs into DB `PaymentProviders.IsEnabled` on migration/startup.

## Quick reference

| Method | Route | Auth | Purpose |
|---|---|---|---|
| POST | `/payments/checkout/sessions` | Student | Create hosted checkout session for a product/price/route |
| GET | `/payments/checkout/methods` | Student | List eligible checkout payment routes |
| GET | `/payments/purchases` | Student | List authenticated student's purchases |
| GET | `/payments/purchases/{PurchaseId:guid}` | Student | Get one student purchase detail |
| POST | `/payments/purchases/{PurchaseId:guid}/refund-requests` | Student | Submit a self-service refund request |
| GET | `/payments/purchases/{PurchaseId:guid}/refund-requests` | Student | List student's refund requests for a purchase |
| GET | `/payments/refund-requests/me` | Student | List authenticated student's refund requests |
| POST | `/payments/refund-requests/{RefundRequestId:guid}/cancel` | Student | Cancel own open refund request |
| POST | `/payments/purchases/{PurchaseId:guid}/refunds` | `payments:IssueRefund` (AppUrn) | Issue direct platform refund for a purchase |
| POST | `/payments/refund-requests/{RefundRequestId:guid}/decide` | `payments:IssueRefund` (AppUrn) | Approve/reject a student refund request |
| GET | `/payments/refund-requests` | `payments:IssueRefund` (AppUrn) | List platform refund requests |
| GET | `/payments/refunds` | `payments:IssueRefund` (AppUrn) | List platform refunds (paginated) |
| POST | `/payments/refunds/{RefundId:guid}/retry` | `payments:IssueRefund` (AppUrn) | Retry a pending refund |
| POST | `/payments/review-cases` | `payments:OpenReview` (tenant/AppUrn) or `payments:AdjustLedger` (AppUrn, `ManualCorrection` only) | Open a manual finance review case |
| GET | `/payments/review-cases` | `payments:OpenReview` (tenant/AppUrn) | List finance review cases |
| GET | `/payments/review-cases/{caseId}` | `payments:OpenReview` (tenant/AppUrn) | Get one finance review case |
| POST | `/payments/review-cases/{caseId}/decide` | `payments:ApproveReview` (AppUrn) | Approve/reject a review case |
| POST | `/payments/review-cases/{caseId}/resolve-apply` | `payments:ApproveReview` (AppUrn) | Apply approved unapplied funds |
| POST | `/payments/review-cases/{caseId}/resolve-return` | `payments:ApproveReview` (AppUrn) | Return approved unapplied funds |
| POST | `/payments/review-cases/{CaseId:guid}/resolve-reversal` | `payments:ApproveReview` (AppUrn) | Resolve provider reversal review case |
| POST | `/payments/reviews/{caseId:guid}/resolve-adjustment` | `payments:AdjustLedger` (AppUrn) | Post approved manual ledger adjustment |
| GET | `/payments/ledger-accounts` | `payments:RecordSettlement` / `payments:AdjustLedger` / `payments:OpenReview` (AppUrn) | List ledger accounts (paginated) |
| GET | `/payments/unapplied-transactions` | `payments:OpenReview` (tenant/AppUrn) | List unapplied provider transactions |
| GET | `/payments/products` | `payments:ManageCatalog` (tenant) | List tenant product catalog |
| POST | `/payments/prices` | `payments:ManageCatalog` (tenant) | Create price for a product |
| POST | `/payments/prices/{PriceId:guid}/archive` | `payments:ManageCatalog` (tenant) | Archive a price |
| GET | `/payments/providers` | `payments:ManageProviders` (AppUrn) | List registered providers and accounts |
| GET | `/payments/provider-accounts/directory` | Any of `ManageProviders`, `ManageAcademySettings`, `ViewAnalytics`, `ViewPlatformAnalytics`, `OpenReview`, `RecordSettlement`, `AdjustLedger` | List provider accounts/routes directory (secret names hidden unless `ManageProviders`) |
| POST | `/payments/provider-accounts` | `payments:ManageProviders` (AppUrn) | Configure a provider account |
| PATCH | `/payments/provider-accounts/{Id:guid}` | `payments:ManageProviders` (AppUrn) | Update provider account external ID / secret names (audited) |
| PATCH | `/payments/provider-accounts/{Id:guid}/status` | `payments:ManageProviders` (AppUrn) | Change provider account status |
| POST | `/payments/provider-accounts/{Id:guid}/routes` | `payments:ManageProviders` (AppUrn) | Configure/upsert provider currency route |
| POST | `/payments/provider-accounts/{Id:guid}/routes/{RouteId:guid}/disable` | `payments:ManageProviders` (AppUrn) | Disable provider currency route |
| GET | `/payments/providers/routes/{RouteId:guid}/risk-overrides` | `payments:ManageAcademySettings` (AppUrn) | List Academy risk overrides for a route |
| GET | `/payments/settings/{TenantId:guid}` | `payments:ManageAcademySettings` (AppUrn) | Get Academy payment settings |
| PUT | `/payments/settings/{TenantId:guid}` | `payments:ManageAcademySettings` (AppUrn) | Upsert Academy payment settings |
| PUT | `/payments/tenants/{TenantId:guid}/routes/{RouteId:guid}/risk-overrides` | `payments:ManageAcademySettings` (AppUrn) | Upsert Academy route risk overrides |
| GET | `/payments/settlements` | `payments:RecordSettlement` / `payments:ViewPlatformAnalytics` (AppUrn) | List historical settlements (paginated) |
| POST | `/payments/settlements/review-cases` | `payments:RecordSettlement` (AppUrn) | Open settlement review case |
| POST | `/payments/settlements/review-cases/{caseId}/revalidate` | `payments:RecordSettlement` (AppUrn) | Revalidate approved settlement intent |
| POST | `/payments/settlements/review-cases/{caseId}/record` | `payments:RecordSettlement` (AppUrn) | Record confirmed settlement transfer |
| GET | `/payments/reconciliation/summary` | `payments:RunReconciliation` (AppUrn) | Get reconciliation dashboard summary |
| GET | `/payments/reconciliation/runs` | `payments:RunReconciliation` (AppUrn) | List reconciliation runs |
| GET | `/payments/reconciliation/findings` | `payments:RunReconciliation` (AppUrn) | List reconciliation findings |
| POST | `/payments/reconciliation/run` | `payments:RunReconciliation` (AppUrn) | Trigger provider/non-provider reconciliation |
| POST | `/payments/reconciliation/findings/{FindingId:guid}/resolve` | `payments:RunReconciliation` (AppUrn) | Mark reconciliation finding resolved |
| GET | `/payments/analytics/revenue` | `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics` | Revenue analytics by partition |
| GET | `/payments/analytics/transactions` | `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics` / `payments:IssueRefund` | Paginated analytics transactions |
| GET | `/payments/analytics/transactions/{PurchaseId:guid}` | `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics` | Transaction analytics drill-down |
| GET | `/payments/analytics/refund-rate` | `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics` | Cohort refund-rate analytics |
| GET | `/payments/analytics/top-products` | `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics` | Top-products analytics |
| GET | `/payments/analytics/settlement-position` | `payments:ViewAnalytics` / `payments:ViewPlatformAnalytics` | Live settlement position analytics |
| POST | `/payments/analytics/rebuild` | `payments:RunReconciliation` (AppUrn) | Rebuild daily purchase analytics projections |
| POST | `/payments/webhooks/stripe` | Anonymous (external Stripe webhook) | Receive signed Stripe webhook |
| POST | `/payments/webhooks/sham-cash/invoice` | Anonymous (external ShamCash webhook) | Receive ShamCash invoice webhook |
| POST | `/payments/webhooks/sham-cash/transactions` | Anonymous (external ShamCash webhook) | Receive ShamCash transactions webhook |
| GET | `/payments/webhooks` | `payments:RunReconciliation` (AppUrn) | List webhook event metadata (no payload blobs) |
| GET | `/payments/webhooks/{EventId:guid}/payload` | `payments:RunReconciliation` (AppUrn) | Read webhook payload (DB or S3 archive) |
| POST | `/payments/webhooks/{eventId}/redrive` | `payments:RunReconciliation` (AppUrn) | Re-enqueue webhook processing |

---

## Checkout

### `POST /payments/checkout/sessions`
- **Source:** `Endpoints/Checkout/CreateCheckoutSessionEndpoint.cs` (`CreateCheckoutSessionEndpoint`)
- **Purpose:** Creates a durable checkout intent/session and asks the selected provider adapter for a hosted checkout URL.
- **Auth:** Student; `ResolveStudentAndTenant` (tenant-user claim + tenant context; `403 Tenant.Mismatch` if claim tenant differs).
- **Request:** JSON body `CreateCheckoutSessionRequest { ProductId: Guid, PriceId: Guid, ProviderCurrencyRouteId: Guid }`; all three required (`NotEmpty`).
- **Response:** `200 OK` `CreateCheckoutSessionResponse { SessionId, TenantId, UserId, ProductId, PriceId, ProviderCurrencyRouteId, Status, ExternalCheckoutId?, CreatedAt, HostedUrl, ExpiresAt?, Metadata { PaymentNote?, ReceiverAddress?, ReceiverName? } }`.
- **Notable errors:** `400` validation; `401` `Auth.Unauthorized`/`Tenant.NotFound`; `403` `Tenant.Mismatch`; `404` `Product.NotFound`; `409` `Checkout.PriceUnavailable`, `Checkout.RouteUnavailable`, `Checkout.CapabilityUnavailable`, `Checkout.PendingIntent`, `Checkout.ProviderSessionExpired`; provider adapter errors via error envelope.
- **Conditional:** Eligibility honors `Payments:Checkout:AllowTestProviders` (default true outside Production; binds from `Payments:Checkout`); selected route must be served by a registered `ICheckoutProvider`.

### `GET /payments/checkout/methods`
- **Source:** `Endpoints/Checkout/GetAvailableCheckoutMethodsEndpoint.cs` (`GetAvailableCheckoutMethodsEndpoint`)
- **Purpose:** Lists active provider currency routes eligible for a product/price and reports whether the student already has active entitlement.
- **Auth:** Student; `ResolveStudentAndTenant`.
- **Request:** Query `GetAvailableCheckoutMethodsRequest { ProductId: Guid, PriceId: Guid }` (both required `NotEmpty`).
- **Response:** `200 OK` `AvailableCheckoutMethodsResponse { Methods: PaymentMethodResponse[] { ProviderCurrencyRouteId, ProviderName, IntegrationCurrency, SettlementCurrency, PresentmentMode }, HasActiveEnrollment: bool }`.
- **Notable errors:** `400` validation; `401` auth/tenant missing; `403` `Tenant.Mismatch`; `404` `Product.NotFound`; `409` `Checkout.ProductUnavailable`, `PriceUnavailable`, `AcademyDisabled`, `AlreadyEnrolled`, `NoCompatibleRoute`.
- **Conditional:** Excludes Test provider accounts when `Payments:Checkout:AllowTestProviders=false`.

## Purchases

### `GET /payments/purchases`
- **Source:** `Endpoints/Purchases/ListStudentPurchasesEndpoint.cs` (`ListStudentPurchasesEndpoint`)
- **Purpose:** Paginated list of the authenticated student's purchases in the current tenant.
- **Auth:** Student; `ResolveStudentAndTenant`.
- **Request:** Query `ListStudentPurchasesRequest { Page: int = 1, PageSize: int = 25 }`; `Page >= 1`, `PageSize` 1–100.
- **Response:** `200 OK` `PurchasePage { Items: PurchaseSummary[] { PurchaseId, ProductId, ItemTitle, SettlementAmount, SettlementCurrency, Status, PaidAt }, TotalCount, Page, PageSize }`.
- **Notable errors:** `400` `Payments.QueryScope`; `401` auth/tenant; `403` `Tenant.Mismatch`.

### `GET /payments/purchases/{PurchaseId:guid}`
- **Source:** `Endpoints/Purchases/GetStudentPurchaseEndpoint.cs` (`GetStudentPurchaseEndpoint`)
- **Purpose:** Returns detail for one purchase belonging to the authenticated student.
- **Auth:** Student; `ResolveStudentAndTenant`.
- **Request:** Route `PurchaseId: guid`.
- **Response:** `200 OK` `PurchaseDetail { PurchaseId, ProductId, PriceId, CheckoutSessionId, ProviderAccountId, ProviderTransactionId, ItemTitle, PresentmentAmount, PresentmentCurrency, SettlementAmount, SettlementCurrency, FxRate?, ProviderFee, CommissionShare, ExternalPaymentId, Status, PaidAt, RefundedAt? }`.
- **Notable errors:** `400` `Payments.QueryScope`; `401` auth/tenant; `403` `Tenant.Mismatch`; `404` `Purchase.NotFound`.

## Refunds

### `POST /payments/purchases/{PurchaseId:guid}/refund-requests`
- **Source:** `Endpoints/Purchases/RequestRefundEndpoint.cs` (`RequestRefundEndpoint`)
- **Purpose:** Submits a student self-service refund request within the Academy refund window for provider-refundable purchases.
- **Auth:** Student; `ResolveStudentAndTenant`.
- **Request:** Route `PurchaseId: guid`; body `RequestRefundRequest { PurchaseId: Guid (route), Reason: string? (max 512) }`.
- **Response:** `200 OK` `RequestRefundResponse { RefundRequestId, PurchaseId, Status }`.
- **Notable errors:** `400` validation/`RefundRequest.Reason`; `401` auth/tenant; `403` `Tenant.Mismatch`; `404` `Purchase.NotFound`; `409` `RefundRequest.ProviderRefundUnsupported`, `SelfServiceDisabled`, `WindowExpired`, `OpenDisputeExists`, `AlreadyOpen`, `PendingRefundExists`, `NoRemainingCapacity`.

### `GET /payments/purchases/{PurchaseId:guid}/refund-requests`
- **Source:** `Endpoints/Purchases/ListStudentPurchaseRefundRequestsEndpoint.cs` (`ListStudentPurchaseRefundRequestsEndpoint`)
- **Purpose:** Lists refund requests submitted by the authenticated student for a specific purchase.
- **Auth:** Student; `ResolveStudentAndTenant`.
- **Request:** Route `PurchaseId: guid`.
- **Response:** `200 OK` `IReadOnlyList<RefundRequestItem> { Id, PurchaseId, TenantId, RequestedByUserId, Reason?, Status, ApprovedAmount?, Currency, DecidedByUserId?, DecidedAt?, DecisionNotes?, RefundId?, CreatedAt }`.
- **Notable errors:** `400` `Payments.QueryScope`; `401` auth/tenant; `403` `Tenant.Mismatch`.

### `GET /payments/refund-requests/me`
- **Source:** `Endpoints/Purchases/ListStudentRefundRequestsEndpoint.cs` (`ListStudentRefundRequestsEndpoint`)
- **Purpose:** Lists the authenticated student's refund requests in the current tenant, optionally filtered by status.
- **Auth:** Student; `ResolveStudentAndTenant`.
- **Request:** Query `Status: string?` (enum name, case-insensitive), `Limit: int = 50` (1–200).
- **Response:** `200 OK` `IReadOnlyList<RefundRequestItem>` (fields as above).
- **Notable errors:** `400` `Payments.QueryScope` / `RefundRequest.Status`; `401` auth/tenant; `403` `Tenant.Mismatch`.

### `POST /payments/refund-requests/{RefundRequestId:guid}/cancel`
- **Source:** `Endpoints/Purchases/CancelRefundRequestEndpoint.cs` (`CancelRefundRequestEndpoint`)
- **Purpose:** Cancels the student's own refund request while it is still `Requested`.
- **Auth:** Student; `ResolveStudentAndTenant`.
- **Request:** Route `RefundRequestId: guid`.
- **Response:** `200 OK` `CancelRefundRequestResponse { RefundRequestId, PurchaseId, Status }`.
- **Notable errors:** `400` validation; `401` auth/tenant; `403` `RefundRequest.NotOwner`; `404` `RefundRequest.NotFound` (includes tenant mismatch); `409` `RefundRequest.InvalidTransition`.

### `POST /payments/purchases/{PurchaseId:guid}/refunds`
- **Source:** `Endpoints/Finance/IssuePlatformRefundEndpoint.cs` (`IssuePlatformRefundEndpoint`)
- **Purpose:** Direct platform-initiated refund for a purchase; reserves refundable capacity and dispatches the provider refund.
- **Auth:** `AccessControl("payments:IssueRefund", AppUrn)`; actor identity required (`401`).
- **Request:** Route `PurchaseId: guid`; body `IssuePlatformRefundHttpRequest { PurchaseId: Guid (route), Amount: decimal? (>0 when set), ReasonCode: string? (max 32), RevokeAccess: bool = false, Reason: string? (max 512) }`.
- **Response:** `200 OK` `IssueRefundResult { RefundId, PurchaseId, Status, ExternalRefundId?, FailureCode?, FailureReason? }`.
- **Notable errors:** `400` validation/`Refund.ReasonCode`/`Refund.Reason`; `401` missing actor; `403` missing permission; `404` `Purchase.NotFound`/`ProviderAccount.NotFound`; `409` `Refund.OpenRefundRequestExists`, `OpenDisputeExists`, `PendingRefundExists`, `ProviderRefundUnsupported`, `Refundability.ExceedsRemaining`; `403`/`404` from access control.

### `POST /payments/refund-requests/{RefundRequestId:guid}/decide`
- **Source:** `Endpoints/Finance/DecideRefundRequestEndpoint.cs` (`DecideRefundRequestEndpoint`)
- **Purpose:** Approves or rejects a student refund request. Approval enforces maker/checker separation, reserves capacity, and dispatches provider refund issuance.
- **Auth:** `AccessControl("payments:IssueRefund", AppUrn)`; actor identity required.
- **Request:** Route `RefundRequestId: guid`; body `DecideRefundRequestHttpRequest { RefundRequestId: Guid (route), Approve: bool, Amount: decimal? (>0 when set), ReasonCode: string? (max 32), RevokeAccess: bool = false, DecisionNotes: string? (max 1024) }`.
- **Response:** `200 OK` `DecideRefundRequestResult { RefundRequestId, PurchaseId, RefundRequestStatus, RefundId?, RefundStatus?, ExternalRefundId?, FailureCode?, FailureReason? }`.
- **Notable errors:** `400` validation/`Refund.ReasonCode`/`RefundRequest.ApprovedAmount`; `401` actor missing; `403` `RefundRequest.MakerChecker` (decider equals requester); `404` `RefundRequest.NotFound`, `Purchase.NotFound`, `ProviderAccount.NotFound`; `409` `RefundRequest.InvalidTransition`, `Refund.OpenDisputeExists`, `PendingRefundExists`, `ProviderRefundUnsupported`, `Refundability.ExceedsRemaining`.

### `GET /payments/refund-requests`
- **Source:** `Endpoints/Finance/ListRefundRequestsEndpoint.cs` (`ListRefundRequestsEndpoint`)
- **Purpose:** Lists platform refund requests, scoped by tenant/purchase/status for finance operators.
- **Auth:** `AccessControl("payments:IssueRefund", AppUrn)` + `ResolveOptionalStaffTenantScope` (tenant-bound actor must supply matching `TenantId`; otherwise `403 Tenant.ScopeRequired`/`Tenant.Mismatch`).
- **Request:** Query `TenantId: Guid?`, `PurchaseId: Guid?`, `Status: string?` (enum), `Limit: int = 50` (1–200).
- **Response:** `200 OK` `IReadOnlyList<RefundRequestItem>`.
- **Notable errors:** `400` `Payments.QueryScope` / `RefundRequest.Status`; `403` permission/tenant scope.

### `GET /payments/refunds`
- **Source:** `Endpoints/Finance/ListRefundsEndpoint.cs` (`ListRefundsEndpoint`)
- **Purpose:** Lists platform refunds with optional tenant, purchase, provider account, and status filters.
- **Auth:** `AccessControl("payments:IssueRefund", AppUrn)` (`az:platform:global:root`).
- **Request:** Query `TenantId: Guid?`, `PurchaseId: Guid?`, `ProviderAccountId: Guid?`, `Status: string?` (`Pending | Succeeded | Failed`), `Page: int = 1`, `PageSize: int = 25` (`1..100`).
- **Response:** `200 OK` `PagedResult<RefundSummaryDto> { Id, PurchaseId, TenantId, ProviderAccountId, ProviderTransactionId?, PaymentReviewCaseId?, Source, RequestedByUserId?, Reason?, ReasonCode, RevokeAccess, Amount, Currency, ExternalRefundId?, ProviderFeeRefunded, Status, CreatedAt, CompletedAt? }`.
- **Notable errors:** `400` `Payments.Pagination` / `Refund.Status`; `403` permission.

### `POST /payments/refunds/{RefundId:guid}/retry`
- **Source:** `Endpoints/Finance/RetryRefundEndpoint.cs` (`RetryRefundEndpoint`)
- **Purpose:** Re-dispatches a pending refund to the provider; returns existing result if already succeeded.
- **Auth:** `AccessControl("payments:IssueRefund", AppUrn)`.
- **Request:** Route `RefundId: guid`.
- **Response:** `200 OK` `IssueRefundResult { RefundId, PurchaseId, Status, ExternalRefundId?, FailureCode?, FailureReason? }`.
- **Notable errors:** `400` validation; `403` permission; `404` `Refund.NotFound`; `409` `Refund.AlreadyFailed`.

## Finance (Review, Unapplied Funds & Manual Correction)

### `POST /payments/review-cases`
- **Source:** `Endpoints/Finance/OpenPaymentReviewEndpoint.cs` (`OpenPaymentReviewEndpoint`)
- **Purpose:** Opens a `PaymentReviewCase` (ApplyUnappliedFunds, UnappliedReturn, ProviderReversal, ManualCorrection, etc.) with evidence and optional target intent/adjustment lines.
- **Auth:** `PaymentsMultiPermissionAuth`: `payments:OpenReview` on `TenantId ? ForTenant(TenantId) : AppUrn`, OR `payments:AdjustLedger` on `AppUrn` (`az:platform:global:root`) when `Type == "ManualCorrection"`; plus `ResolveOptionalStaffTenantScope`; actor identity required.
- **Request:** Body `OpenPaymentReviewRequest { TenantId: Guid?, Type: string (required; case type enum), ProviderAccountId: Guid (required), ProviderTransactionId: Guid?, CheckoutSessionId: Guid?, TargetUserId: Guid?, TargetProductId: Guid?, TargetPriceId: Guid?, TargetProviderCurrencyRouteId: Guid?, PurchaseId: Guid?, Amount: decimal (>0), Currency: string (3 chars, trimmed/uppercased), ReasonCode: string?, RevokeAccess: bool?, ProviderSupportReference: string? (max 255), EvidenceReference: string (required, max 512), AdjustmentLines: ManualAdjustmentLineInput[]? { AccountId: Guid, Direction: string, Amount: decimal, Currency: string } }`.
- **Response:** `201 Created` `PaymentReviewCaseDto { Id, TenantId?, ProviderAccountId, PayableAccountId?, CheckoutSessionId?, TargetUserId?, TargetProductId?, TargetPriceId?, TargetProviderCurrencyRouteId?, PurchaseId?, ProviderTransactionId?, ResolutionProviderTransactionId?, Amount, Currency, Type, Status, OpenedByUserId, ApprovedByUserId?, ProviderSupportReference?, EvidenceReference, Resolution?, CreatedAt, ResolvedAt?, AdjustmentLines? }`.
- **Notable errors:** `400` validation (`PaymentReviewCase.Type`, amount/currency/date/evidence/line validation); `401` missing actor; `403` tenant scope / `PaymentReview.UnmatchedMovementRequiresPlatformScope` / `PaymentReview.TenantMismatch`; `404` `PaymentReview.MovementNotFound`, `CheckoutSession.NotFound`, `Purchase.NotFound`, `Product.NotFound`, `PaymentReview.TargetNotFound`; `409` `PaymentReview.InvalidMovement`, `CurrencyMismatch`, `NotUnappliedReceipt`, `OpenCaseAlreadyExists`, `MovementAlreadyPurchased`, `ApplyCaseAlreadyExists`, `PurchaseMismatch`, `AmountExceedsPurchase`, `PriceInactive`, `RouteDisabled`, `ProviderAccountMismatch`, `TargetSnapshotMismatch`, `PriceMismatch`, `SettingsMissing`, `ActiveEnrollmentExists`, etc.

### `GET /payments/review-cases`
- **Source:** `Endpoints/Finance/ListReviewCasesEndpoint.cs` (`ListReviewCasesEndpoint`)
- **Purpose:** Lists finance review cases with optional tenant/status/type/provider-account filters.
- **Auth:** `AccessControl("payments:OpenReview", TenantId ? ForTenant(TenantId) : AppUrn)`; `ResolveOptionalStaffTenantScope`.
- **Request:** Query `TenantId: Guid?`, `Status: string?` (enum), `Type: string?` (enum), `ProviderAccountId: Guid?`, `Page: int = 1`, `PageSize: int = 25` (1–100).
- **Response:** `200 OK` `PaymentReviewCasesPage { Items: PaymentReviewCaseDto[], TotalCount, Page, PageSize }`.
- **Notable errors:** `400` `Payments.Pagination`/`Payments.Tenant`/`Payments.ProviderAccount`/`PaymentReviewCase.Status`/`Type`; `403` permission/tenant scope.

### `GET /payments/review-cases/{caseId}`
- **Source:** `Endpoints/Finance/GetReviewCaseEndpoint.cs` (`GetReviewCaseEndpoint`)
- **Purpose:** Returns one finance review case, optionally scoped to a requested tenant.
- **Auth:** `AccessControl("payments:OpenReview", TenantId ? ForTenant(TenantId) : AppUrn)`; `ResolveOptionalStaffTenantScope`.
- **Request:** Route `caseId` (Guid by handler binding; route template has no `:guid` constraint); query `TenantId: Guid?`.
- **Response:** `200 OK` `PaymentReviewCaseDto`.
- **Notable errors:** `400` `PaymentReviewCase.Identity`; `403` tenant scope / `PaymentReviewCase.TenantMismatch`; `404` `PaymentReviewCase.NotFound`.

### `POST /payments/review-cases/{caseId}/decide`
- **Source:** `Endpoints/Finance/DecidePaymentReviewEndpoint.cs` (`DecidePaymentReviewEndpoint`)
- **Purpose:** Approves or rejects an open finance review case; approval may reserve/apply related effects per case type.
- **Auth:** `AccessControl("payments:ApproveReview", AppUrn)`; actor identity required.
- **Request:** Route `caseId` (no `:guid` constraint); body `DecidePaymentReviewRequest { CaseId: Guid (route), Approve: bool, Notes: string? (max 1024) }`.
- **Response:** `200 OK` `PaymentReviewCaseDto`.
- **Notable errors:** `400` validation; `401` actor missing; `403` permission; `404` `PaymentReviewCase.NotFound`, `PaymentReview.MovementNotFound`, `Purchase.NotFound`; `409` `PaymentReviewCase.InvalidType`/`NotApproved`/invalid transitions, `PaymentReview.MovementMissing`/`MovementAlreadyPurchased`/`ApplyCaseAlreadyExists`/`InvalidProviderReversal`/`TenantMismatch`/`PurchaseMismatch`/`RefundAlreadyReserved`, and type-specific conflicts.

### `POST /payments/review-cases/{caseId}/resolve-apply`
- **Source:** `Endpoints/Finance/ApplyUnappliedFundsEndpoint.cs` (`ApplyUnappliedFundsEndpoint`)
- **Purpose:** Resolves an approved `ApplyUnappliedFunds` review case by applying the unapplied receipt to a purchase/enrollment intent.
- **Auth:** `AccessControl("payments:ApproveReview", AppUrn)`; actor identity required.
- **Request:** Route `caseId` (no `:guid` constraint); body `ApplyUnappliedFundsRequest { CaseId: Guid (route), Resolution: string? (max 1024) }`.
- **Response:** `200 OK` `ApplyUnappliedFundsResponse { CaseId, PurchaseId, LedgerEntryId, IsDuplicate }`.
- **Notable errors:** `400` validation; `401` actor missing; `404` `PaymentReviewCase.NotFound`, `CheckoutSession.NotFound`, `Product.NotFound`; `409` `PaymentReviewCase.InvalidType`/`NotApproved`/`TargetMissing`/`MovementMissing`, `ApplyUnappliedFunds.ActiveEnrollmentExists`/`MovementAlreadyPurchased`/`SnapshotMissing`/`ProviderAccountMismatch`/`PriceMismatch`/`StructuralAccountsMissing`.

### `POST /payments/review-cases/{caseId}/resolve-return`
- **Source:** `Endpoints/Finance/ReturnUnappliedFundsEndpoint.cs` (`ReturnUnappliedFundsEndpoint`)
- **Purpose:** Resolves an approved `UnappliedReturn` review case by recording an outgoing provider movement returning the funds.
- **Auth:** `AccessControl("payments:ApproveReview", AppUrn)`; actor identity required.
- **Request:** Route `caseId` (no `:guid` constraint); body `ReturnUnappliedFundsRequest { CaseId: Guid (route), ExternalTransactionId: string (required, max 255), OccurredAt: DateTime (required), EvidenceReference: string (required, max 512), Resolution: string? (max 1024) }`.
- **Response:** `200 OK` `ReturnUnappliedFundsResponse { CaseId, OutgoingProviderTransactionId, LedgerEntryId, IsDuplicate }`.
- **Notable errors:** `400` validation; `401` actor missing; `404` `PaymentReviewCase.NotFound`, `PaymentReviewCase.MovementNotFound`; `409` `PaymentReviewCase.InvalidType`/`NotApproved`/`AlreadyResolved`/`MovementMissing`, `UnappliedReturn.OutgoingMovementTypeMismatch`/`OutgoingMovementAmountMismatch`/`OutgoingMovementAlreadyLinked`/`StructuralAccountsMissing`.

### `POST /payments/review-cases/{CaseId:guid}/resolve-reversal`
- **Source:** `Endpoints/Finance/ReversePurchaseFromSupportEndpoint.cs` (`ReversePurchaseFromSupportEndpoint`)
- **Purpose:** Resolves an approved `ProviderReversal` review case by recording the outgoing reversal, refund, ledger entry, purchase status transition, and optional access revocation.
- **Auth:** `AccessControl("payments:ApproveReview", AppUrn)`; actor identity required.
- **Request:** Route `CaseId: guid`; body `ReversePurchaseFromSupportRequest { CaseId: Guid (route), ExternalTransactionId: string (required, max 255), OccurredAt: DateTime (required), EvidenceReference: string (required, max 512), Resolution: string? (max 1024) }`.
- **Response:** `200 OK` `ReversePurchaseFromSupportResponse { CaseId, RefundId, PurchaseId, OutgoingProviderTransactionId, LedgerEntryId, PurchaseStatus, AccessRevocationRequested, IsDuplicate }`.
- **Notable errors:** `400` validation; `401` actor missing; `403` permission; `404` `PaymentReviewCase.NotFound`, `Purchase.NotFound`, `Product.NotFound`; `409` `PaymentReviewCase.InvalidType`/`AlreadyResolved`/`NotApproved`/`PurchaseMissing`, `ProviderReversal.OutgoingMovementTypeMismatch`/`OutgoingMovementAmountMismatch`/`OutgoingMovementAlreadyLinked`/`RefundReservationMissing`/`StructuralAccountsMissing`.

### `POST /payments/reviews/{caseId:guid}/resolve-adjustment`
- **Source:** `Endpoints/Finance/ResolveManualCorrectionEndpoint.cs` (`ResolveManualCorrectionEndpoint`)
- **Purpose:** Resolves an approved `ManualCorrection` review case by posting a balanced `ManualAdjustment` ledger entry from its immutable adjustment lines.
- **Auth:** `AccessControl("payments:AdjustLedger", AppUrn)`; actor identity required.
- **Request:** Route `caseId: guid`; body `ResolveManualCorrectionRequest { CaseId: Guid (route), Resolution: string? (max 1024) }`.
- **Response:** `200 OK` `ResolveManualCorrectionResponse { CaseId, LedgerEntryId, IsDuplicate }`.
- **Notable errors:** `400` validation (`ManualCorrection.ForbiddenAccountRole`/`ProviderAccountMismatch`/`CurrencyMismatch`/`TenantMismatch`); `401` actor missing; `403` permission; `404` `PaymentReviewCase.NotFound`/`ManualCorrection.AccountNotFound`; `409` `PaymentReviewCase.InvalidType`/`NotApproved`/`ResolvedWithoutLedgerEntry`, `ManualCorrection.AccountInactive`/`TenantMissing`/`AdjustmentLinesMissing`.

### `GET /payments/ledger-accounts`
- **Source:** `Endpoints/Finance/ListLedgerAccountsEndpoint.cs` (`ListLedgerAccountsEndpoint`)
- **Purpose:** Lists ledger accounts for finance discovery (settlements, manual corrections, and review cases).
- **Auth:** `PaymentsMultiPermissionAuth`: any of `payments:RecordSettlement`, `payments:AdjustLedger`, `payments:OpenReview` on `AppUrn` (`az:platform:global:root`).
- **Request:** Query `TenantId: Guid?`, `ProviderAccountId: Guid?`, `Currency: string?` (3-letter ISO), `Role: string?` (`LedgerAccountRole`), `Page: int = 1`, `PageSize: int = 50` (`1..100`).
- **Response:** `200 OK` `PagedResult<LedgerAccountDto> { Id, Name, Role, Type, Currency, TenantId?, ProviderAccountId?, IsActive, CreatedAt }`.
- **Notable errors:** `400` `Payments.Pagination` / `Payments.Currency` / `LedgerAccount.Role`; `403` permission.

### `GET /payments/unapplied-transactions`
- **Source:** `Endpoints/Finance/ListUnappliedTransactionsEndpoint.cs` (`ListUnappliedTransactionsEndpoint`)
- **Purpose:** Lists unapplied provider receipts/transactions with remaining-balance and attribution details.
- **Auth:** `AccessControl("payments:OpenReview", TenantId ? ForTenant(TenantId) : AppUrn)`; `ResolveOptionalStaffTenantScope`.
- **Request:** Query `TenantId: Guid?`, `ProviderAccountId: Guid?`, `OnlyWithRemainingBalance: bool = true`, `Page: int = 1`, `PageSize: int = 25` (1–100).
- **Response:** `200 OK` `UnappliedTransactionsPage { Items: UnappliedTransactionSummary[] { ProviderTransactionId, ProviderAccountId, ProviderName, ExternalTransactionId, ExternalPaymentId?, ExternalObjectId?, Type, Direction, OriginalAmount, RemainingUnappliedBalance, ApprovedUnresolvedAmount, Currency, OccurredAt, RecordedAt, LinkedCheckoutSessionId?, AttributableTenantId?, Reason? }, TotalCount, Page, PageSize }`.
- **Notable errors:** `400` `Payments.Pagination`/`Payments.Tenant`/`Payments.ProviderAccount`; `403` permission/tenant scope.

## Catalog

### `GET /payments/products`
- **Source:** `Endpoints/Catalog/ListProductsEndpoint.cs` (`ListProductsEndpoint`)
- **Purpose:** Paginated tenant product catalog mirror with price summaries.
- **Auth:** `AccessControl("payments:ManageCatalog", (_, tenantId) => ForTenant(tenantId))`; tenant resolved from `ITenantProvider` (`401` if missing).
- **Request:** Query `Page: int = 1`, `PageSize: int = 25` (1–100).
- **Response:** `200 OK` `ProductCatalogPage { Items: ProductCatalogItem[] { ProductId, TenantId, ItemType, ItemId, ParentContainerId?, TargetResourceArn, Title, SourceAvailability, SourceVersion, CreatedAt, UpdatedAt?, Prices: ProductPriceSummary[] { PriceId, Amount, Currency, IsActive, CreatedAt, ArchivedAt? } }, TotalCount, Page, PageSize }`.
- **Notable errors:** `400` `Payments.QueryScope`; `401` tenant context; `403` permission.

### `POST /payments/prices`
- **Source:** `Endpoints/Catalog/CreatePriceEndpoint.cs` (`CreatePriceEndpoint`)
- **Purpose:** Creates an active price for a mirrored tenant product.
- **Auth:** `AccessControl("payments:ManageCatalog", tenant-scoped)`; tenant context + actor identity required.
- **Request:** Body `CreatePriceRequest { ProductId: Guid (required), Amount: decimal (>0), Currency: string (3 chars, trimmed/uppercased) }`.
- **Response:** `201 Created` `PriceResponse { PriceId, TenantId, ProductId, Amount, Currency, IsActive, CreatedAt }`.
- **Notable errors:** `400` validation; `401` tenant/actor missing; `403` permission; `404` `Product.NotFound`; `409` `Price.ActiveExists` (same product/currency active price).

### `POST /payments/prices/{PriceId:guid}/archive`
- **Source:** `Endpoints/Catalog/ArchivePriceEndpoint.cs` (`ArchivePriceEndpoint`)
- **Purpose:** Archives a price so it can no longer be used for new checkouts.
- **Auth:** `AccessControl("payments:ManageCatalog", tenant-scoped)`; tenant context required.
- **Request:** Route `PriceId: guid`.
- **Response:** `204 No Content`.
- **Notable errors:** `400` validation; `401` tenant missing; `403` permission; `404` `Price.NotFound`.

## Providers

### `GET /payments/providers`
- **Source:** `Endpoints/Providers/ListPaymentProvidersEndpoint.cs` (`ListPaymentProvidersEndpoint`)
- **Purpose:** Lists registered payment providers (with adapter-registration status) and configured provider accounts/routes.
- **Auth:** `AccessControl("payments:ManageProviders", AppUrn)`.
- **Request:** None.
- **Response:** `200 OK` `PaymentProvidersCatalog { Providers: RegisteredPaymentProviderDto[] { Name, DisplayName, IsEnabled, AdapterRegistered, CreatedAt }, Accounts: ProviderAccountDto[] { Id, ProviderName, Environment, ExternalAccountId, Status, CredentialSecretName, WebhookSecretName, CreatedAt, UpdatedAt?, Routes: ProviderRouteDto[] { Id, ProviderAccountId, IntegrationCurrency, SettlementCurrency, PresentmentMode, IsEnabled, ShortHoldDays, ReserveRate, DisputeHoldDays, RequiresDailyReconciliation } } }`.
- **Notable errors:** `403` permission.

### `GET /payments/provider-accounts/directory`
- **Source:** `Endpoints/Providers/ListProviderAccountsDirectoryEndpoint.cs` (`ListProviderAccountsDirectoryEndpoint`)
- **Purpose:** Returns configured provider accounts and currency routes without secret names unless the caller holds `payments:ManageProviders`.
- **Auth:** `PaymentsMultiPermissionAuth`: any of `payments:ManageProviders`, `payments:ManageAcademySettings`, `payments:ViewAnalytics` (tenant-scoped), `payments:ViewPlatformAnalytics`, `payments:OpenReview` (platform or tenant-scoped), `payments:RecordSettlement`, `payments:AdjustLedger`.
- **Request:** None.
- **Response:** `200 OK` `IReadOnlyList<ProviderDirectoryAccountDto> { Id, ProviderName, Environment, Status, Routes: [{ Id, IntegrationCurrency, SettlementCurrency, PresentmentMode, IsEnabled }], CredentialSecretName?, WebhookSecretName? }` (secret names omitted from JSON unless authorized by `payments:ManageProviders`).
- **Notable errors:** `403` permission.

### `POST /payments/provider-accounts`
- **Source:** `Endpoints/Providers/ConfigureProviderAccountEndpoint.cs` (`ConfigureProviderAccountEndpoint`)
- **Purpose:** Creates/registers a provider account configuration.
- **Auth:** `AccessControl("payments:ManageProviders", AppUrn)`.
- **Request:** Body `ConfigureProviderAccountRequest { Id: Guid? (optional; server generates Guid v7 if null/empty), ProviderName: string (required, max 32), Environment: string (Test|Live), ExternalAccountId: string (required, max 255), Status: string = "Active" (Active|Degraded|Disabled), CredentialSecretName: string (required, max 255), WebhookSecretName: string (required, max 255) }`.
- **Response:** `201 Created` `ProviderAccountDto`.
- **Notable errors:** `400` validation (`ProviderAccount.Environment`/`Status`, lengths); `403` permission; `409` `Provider.Disabled` (provider not registered/enabled in Payments).
- **Conditional:** Provider must exist in `Payments:EnabledProviders`.

### `PATCH /payments/provider-accounts/{Id:guid}`
- **Source:** `Endpoints/Providers/UpdateProviderAccountEndpoint.cs` (`UpdateProviderAccountEndpoint`)
- **Purpose:** Rotates provider account secret reference names (`credentialSecretName`, `webhookSecretName`). Accepts secret **names** only (never secret values) and writes an audit entry (`ProviderAccountUpdated`) to `PaymentsAuditLogs`. `externalAccountId` is immutable per the `Payments.ProviderAccounts` DB trigger; supplying a different value returns `409 Conflict` (`ProviderAccount.IdentityImmutable`), while supplying the existing value is treated as a no-op.
- **Auth:** `AccessControl("payments:ManageProviders", AppUrn)`.
- **Request:** Route `Id: guid`; body `UpdateProviderAccountRequest { Id: Guid (route), ExternalAccountId: string? (max 255; immutable), CredentialSecretName: string? (max 255), WebhookSecretName: string? (max 255) }` (at least one field required).
- **Response:** `200 OK` `ProviderAccountDto`.
- **Notable errors:** `400` validation (`ProviderAccount.NoChanges`, `ProviderAccount.Identity`, `ProviderAccount.SecretReference`); `403` permission; `404` `ProviderAccount.NotFound`; `409` `ProviderAccount.IdentityImmutable`.

### `PATCH /payments/provider-accounts/{Id:guid}/status`
- **Source:** `Endpoints/Providers/SetProviderAccountStatusEndpoint.cs` (`SetProviderAccountStatusEndpoint`)
- **Purpose:** Changes a provider account's operational status.
- **Auth:** `AccessControl("payments:ManageProviders", AppUrn)`.
- **Request:** Route `Id: guid`; body `SetProviderAccountStatusRequest { Id: Guid (route), Status: string (Active|Degraded|Disabled) }`.
- **Response:** `200 OK` `ProviderAccountDto`.
- **Notable errors:** `400` `ProviderAccount.Status`; `403` permission; `404` `ProviderAccount.NotFound`; domain conflict when reactivating with unresolved critical reconciliation findings (`409`).

### `POST /payments/provider-accounts/{Id:guid}/routes`
- **Source:** `Endpoints/Providers/ConfigureProviderCurrencyRouteEndpoint.cs` (`ConfigureProviderCurrencyRouteEndpoint`)
- **Purpose:** Creates/updates a provider currency route (presentment/settlement currencies, holds/reserve, reconciliation requirement).
- **Auth:** `AccessControl("payments:ManageProviders", AppUrn)`.
- **Request:** Route `Id: guid`; body `ConfigureProviderCurrencyRouteRequest { Id: Guid (route), RouteId: Guid? (optional; server generates Guid v7 if null/empty), IntegrationCurrency: string (3 chars), SettlementCurrency: string (3 chars), PresentmentMode: string = "Exact" (Exact|Adaptive), Enabled: bool, ShortHoldDays: short (>=0), ReserveRate: decimal (0–1), DisputeHoldDays: short (>=0), RequiresDailyReconciliation: bool }`.
- **Response:** `200 OK` `ProviderRouteDto`.
- **Notable errors:** `400` validation (`ProviderCurrencyRoute.PresentmentMode`, currency lengths/currency route domain validation); `403` permission; `404` `ProviderAccount.NotFound`; `409`/domain errors if route unsupported by adapter capability or account settlement-currency validation fails.
- **Conditional:** Enabled routes require a registered provider adapter supporting the currency route and settlement currency.

### `POST /payments/provider-accounts/{Id:guid}/routes/{RouteId:guid}/disable`
- **Source:** `Endpoints/Providers/DisableProviderCurrencyRouteEndpoint.cs` (`DisableProviderCurrencyRouteEndpoint`)
- **Purpose:** Disables a provider currency route.
- **Auth:** `AccessControl("payments:ManageProviders", AppUrn)`.
- **Request:** Route `Id: guid`, `RouteId: guid` (bound via `Route<Guid>`; no body).
- **Response:** `204 No Content`.
- **Notable errors:** `400` validation; `403` permission; `404` `ProviderAccount.NotFound` (and route-not-found domain error).

### `GET /payments/providers/routes/{RouteId:guid}/risk-overrides`
- **Source:** `Endpoints/Providers/ListRouteRiskOverridesEndpoint.cs` (`ListRouteRiskOverridesEndpoint`)
- **Purpose:** Lists per-Academy risk overrides configured for a provider currency route.
- **Auth:** `AccessControl("payments:ManageAcademySettings", AppUrn)`.
- **Request:** Route `RouteId: guid`.
- **Response:** `200 OK` `IReadOnlyList<AcademyProviderRiskOverrideDto> { Id, TenantId, ProviderCurrencyRouteId, ShortHoldDays?, ReserveRate?, DisputeHoldDays?, EffectiveShortHoldDays, EffectiveReserveRate, EffectiveDisputeHoldDays, UpdatedByUserId, UpdatedAt }`.
- **Notable errors:** `400` route identity validation; `403` permission; `404` `ProviderCurrencyRoute.NotFound`.

## Settings

### `GET /payments/settings/{TenantId:guid}`
- **Source:** `Endpoints/Settings/GetAcademyPaymentSettingsEndpoint.cs` (`GetAcademyPaymentSettingsEndpoint`)
- **Purpose:** Returns an Academy's payment settings.
- **Auth:** `AccessControl("payments:ManageAcademySettings", AppUrn)`.
- **Request:** Route `TenantId: guid`.
- **Response:** `200 OK` `AcademyPaymentSettingsDto { Id, TenantId, OnlineSellingEnabled, CommissionShare, RefundWindowDays?, UpdatedByUserId?, CreatedAt, UpdatedAt? }`.
- **Notable errors:** `400` `Payments.QueryScope`; `403` permission; `404` `AcademyPaymentSettings.NotFound`.

### `PUT /payments/settings/{TenantId:guid}`
- **Source:** `Endpoints/Settings/UpdateAcademyPaymentSettingsEndpoint.cs` (`UpdateAcademyPaymentSettingsEndpoint`)
- **Purpose:** Upserts Academy payment settings (online selling, commission share, refund window); enabling online selling also ensures Academy payable accounts.
- **Auth:** `AccessControl("payments:ManageAcademySettings", AppUrn)`; actor identity required.
- **Request:** Route `TenantId: guid`; body `UpdateAcademyPaymentSettingsRequest { TenantId: Guid (route), OnlineSellingEnabled: bool, CommissionShare: decimal (0–1), RefundWindowDays: short? (0–365 when set) }`.
- **Response:** `200 OK` `AcademyPaymentSettingsDto`.
- **Notable errors:** `400` validation/domain policy; `401` actor missing; `403` permission.

### `PUT /payments/tenants/{TenantId:guid}/routes/{RouteId:guid}/risk-overrides`
- **Source:** `Endpoints/Settings/UpsertAcademyProviderRiskOverrideEndpoint.cs` (`UpsertAcademyProviderRiskOverrideEndpoint`)
- **Purpose:** Upserts sparse stricter-only risk overrides (`ShortHoldDays`, `ReserveRate`, `DisputeHoldDays`) for an Academy on a route; effective values cannot weaken route defaults.
- **Auth:** `AccessControl("payments:ManageAcademySettings", AppUrn)`; actor identity required.
- **Request:** Route `TenantId: guid`, `RouteId: guid`; body `UpsertAcademyProviderRiskOverrideRequest { TenantId: Guid (route), RouteId: Guid (route), ShortHoldDays: short? (>=0), ReserveRate: decimal? (0–1), DisputeHoldDays: short? (>=0) }`.
- **Response:** `200 OK` `AcademyProviderRiskOverrideDto`.
- **Notable errors:** `400` validation; `401` actor missing; `403` permission; `404` `ProviderCurrencyRoute.NotFound`; `409`/domain validation if weaker than route defaults or dispute hold < short hold.

## Settlements

### `GET /payments/settlements`
- **Source:** `Endpoints/Settlements/ListSettlementsEndpoint.cs` (`ListSettlementsEndpoint`)
- **Purpose:** Lists recorded historical settlements, including `ExternalReference`, `LedgerEntryId`, and `StaleSettlementFindingId` when a critical `StaleSettlement` reconciliation finding exists.
- **Auth:** `PaymentsMultiPermissionAuth`: either `payments:RecordSettlement` or `payments:ViewPlatformAnalytics` on `AppUrn` (`az:platform:global:root`).
- **Request:** Query `TenantId: Guid?`, `ProviderAccountId: Guid?`, `Currency: string?` (3-letter ISO), `Page: int = 1`, `PageSize: int = 25` (`1..100`).
- **Response:** `200 OK` `PagedResult<SettlementDto>`.
- **Notable errors:** `400` `Payments.Pagination` / `Payments.Currency`; `403` permission.

### `POST /payments/settlements/review-cases`
- **Source:** `Endpoints/Settlements/OpenSettlementReviewEndpoint.cs` (`OpenSettlementReviewEndpoint`)
- **Purpose:** Opens a `Settlement` review case (maker step) for a payable and source account; enforces at most one in-flight settlement case per payable.
- **Auth:** `AccessControl("payments:RecordSettlement", AppUrn)` (`az:platform:global:root`); actor identity required. Maker != checker preserved during decision/recording.
- **Request:** Body `OpenSettlementReviewRequest { TenantId: Guid, ProviderAccountId: Guid, PayableAccountId: Guid, SourceAccountId: Guid, DestinationSnapshot: string (required, JSON object), Amount: decimal (>0), Currency: string (3 chars, trimmed/uppercased), ProviderSupportReference: string? (max 255), EvidenceReference: string (required, max 512) }`.
- **Response:** `201 Created` `PaymentReviewCaseDto`.
- **Notable errors:** `400` validation (`Settlement.DestinationSnapshot`, currency/amount); `401` actor missing; `404` `ProviderAccount.NotFound`, `Settlement.PayableAccountNotFound`, `Settlement.SourceAccountNotFound`; `409` `Settlement.InvalidPayableAccount`/source account role/currency eligibility conflicts and in-flight settlement case conflict.

### `POST /payments/settlements/review-cases/{caseId}/revalidate`
- **Source:** `Endpoints/Settlements/RevalidateSettlementIntentEndpoint.cs` (`RevalidateSettlementIntentEndpoint`)
- **Purpose:** Revalidates an approved settlement review case under payable lock and returns whether the requested amount is currently settleable.
- **Auth:** `AccessControl("payments:RecordSettlement", AppUrn)`; actor identity required.
- **Request:** Route `caseId` (`Route<Guid>`, no `:guid` constraint; no body). Validator requires `CaseId` non-empty.
- **Response:** `200 OK` `SettlementRevalidationDto { CaseId, IsValid, BlockedReason?, RequestedAmount, Position? }` (`IsValid=false` with `BlockedReason` for non-Approved status, missing accounts, account mismatch, missing route policy, evaluation failure/account block, or `InsufficientSettleableBalance`).
- **Notable errors:** `400` validation; `401` actor missing; `403` permission; `404` `PaymentReviewCase.NotFound`; `409` `PaymentReviewCase.InvalidType` (non-Settlement case).

### `POST /payments/settlements/review-cases/{caseId}/record`
- **Source:** `Endpoints/Settlements/RecordSettlementEndpoint.cs` (`RecordSettlementEndpoint`)
- **Purpose:** Records a confirmed out-of-band settlement transfer, posts `Dr AcademyPayable / Cr SourceAccount`, resolves the approved review case, and audits atomically. Maker must be the recorder; checker must be a different approver.
- **Auth:** `AccessControl("payments:RecordSettlement", AppUrn)`; actor identity required.
- **Request:** Route `caseId` (no `:guid` constraint); body `RecordSettlementRequest { CaseId: Guid (route), ProviderTransactionId: Guid? (required for ProviderAsset sources; forbidden for Bank/Cash), ExternalReference: string (required, max 255), EvidenceReference: string (required, max 512), Notes: string? (max 512) }`.
- **Response:** `201 Created` `SettlementDto { Id, TenantId, ProviderAccountId, PaymentReviewCaseId, PayableAccountId, SourceAccountId, ProviderTransactionId?, Amount, Currency, RecordedByUserId, ApprovedByUserId, RecordedAt, ExternalReference, DestinationSnapshot, EvidenceReference, Notes?, LedgerEntryId?, StaleSettlementFindingId?, IsStaleSettlement }`.
- **Notable errors:** `400` validation (`Settlement.ProviderTransactionRequired`/`ProviderTransactionForbidden`, field lengths); `401` actor missing; `403` `Settlement.MakerCheckerViolation` (recorder == approver), `Settlement.RecorderMustBeMaker` (recorder != maker); `404` `PaymentReviewCase.NotFound`, `Settlement.SourceAccountNotFound`, `Settlement.ProviderTransactionNotFound`, `Settlement.PayableAccountNotFound`; `409` `PaymentReviewCase.InvalidType`/`NotApproved`, `Settlement.AlreadyRecorded`, `Settlement.InvalidReviewIntent`, `ProviderTransactionMismatch`, `ProviderTransactionAlreadyLinked`, `InvalidSourceAccount`. A stale settlement is still booked once and tagged with a critical finding.

## Reconciliation

### `GET /payments/reconciliation/summary`
- **Source:** `Endpoints/Reconciliation/GetReconciliationSummaryEndpoint.cs` (`GetReconciliationSummaryEndpoint`)
- **Purpose:** Dashboard summary: last run status/age/watermark per run kind, plus open finding counts by severity and kind.
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)`.
- **Request:** Query `ProviderAccountId: Guid?`.
- **Response:** `200 OK` `ReconciliationSummaryDto { GeneratedAtUtc, ProviderAccountId?, Kinds: ReconciliationKindSummaryDto[] { Kind, ProviderAccountId?, ProviderName?, LastRunId?, LastRunStatus?, LastRunStartedAt?, LastRunFinishedAt?, LastRunAgeSeconds?, SyncedUntilUtc? }, OpenFindingsTotal, OpenFindingsBySeverity, OpenFindingsByKind }`.
- **Notable errors:** `403` permission.

### `GET /payments/reconciliation/runs`
- **Source:** `Endpoints/Reconciliation/ListReconciliationRunsEndpoint.cs` (`ListReconciliationRunsEndpoint`)
- **Purpose:** Paginated reconciliation run history, filterable by provider account and run kind.
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)`.
- **Request:** Query `ProviderAccountId: Guid?`, `Kind: string?` (enum), `Page: int = 1`, `PageSize: int = 25` (1–100).
- **Response:** `200 OK` `ReconciliationRunPage { Items: ReconciliationRunDto[] { Id, ProviderAccountId?, ProviderName?, Kind, StartedAt, FinishedAt?, Status, CountsJson?, TriggeredBy, FindingsCount }, TotalCount, Page, PageSize }`.
- **Notable errors:** `400` `Reconciliation.Kind`/pagination; `403` permission.

### `GET /payments/reconciliation/findings`
- **Source:** `Endpoints/Reconciliation/ListReconciliationFindingsEndpoint.cs` (`ListReconciliationFindingsEndpoint`)
- **Purpose:** Paginated reconciliation findings, filterable by run, provider account, severity, and resolution state.
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)`.
- **Request:** Query `RunId: Guid?`, `ProviderAccountId: Guid?`, `Severity: string?` (enum), `UnresolvedOnly: bool?`, `Page: int = 1`, `PageSize: int = 25` (1–100).
- **Response:** `200 OK` `ReconciliationFindingPage { Items: ReconciliationFindingDto[] { Id, RunId, ProviderAccountId?, RunKind, Severity, Kind, AggregateId?, Detail, ResolvedAt?, ResolvedByUserId? }, TotalCount, Page, PageSize }`.
- **Notable errors:** `400` `Reconciliation.Severity`/pagination; `403` permission.

### `POST /payments/reconciliation/run`
- **Source:** `Endpoints/Reconciliation/RunReconciliationEndpoint.cs` (`RunReconciliationEndpoint`)
- **Purpose:** Triggers provider reconciliation (all active/degraded accounts or one provider account) or a non-provider reconciliation kind.
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)`.
- **Request:** Body `RunReconciliationRequest { ProviderAccountId: Guid?, Kind: string? }` (empty defaults to `LedgerVsProvider`; non-provider kinds delegate to `RunNonProviderReconciliation`; `TriggeredBy` derived from actor as `operator:{id}` or `"operator"`).
- **Response:** `200 OK` `IReadOnlyList<ReconciliationRunDto>`.
- **Notable errors:** `400` `Reconciliation.Kind`; `404` `ProviderAccount.NotFound` when a requested account has no active/degraded target, or provider capability unavailable for an explicitly requested account; `403` permission.

### `POST /payments/reconciliation/findings/{FindingId:guid}/resolve`
- **Source:** `Endpoints/Reconciliation/ResolveReconciliationFindingEndpoint.cs` (`ResolveReconciliationFindingEndpoint`)
- **Purpose:** Marks a reconciliation finding resolved and records the resolving operator.
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)`; operator identity required (handler returns `401 Auth.Unauthorized` if missing).
- **Request:** Route `FindingId: guid`.
- **Response:** `200 OK` `ReconciliationFindingDto`.
- **Notable errors:** `400` validation; `401` operator identity missing; `403` permission; `404` `ReconciliationFinding.NotFound`.

## Analytics

All analytics read endpoints use `AnalyticsEndpointAuth`: requires tenant-scoped `payments:ViewAnalytics` or platform `payments:ViewPlatformAnalytics`; a tenant-bound staff actor must pass a matching `TenantId` (otherwise `403` `Tenant.ScopeRequired`/`Tenant.Mismatch`), while an unbound platform actor can omit `TenantId` (platform-wide) or specify one (checked against tenant permission). Results are strictly partitioned by `(ProviderAccountId, SettlementCurrency)`.

### `GET /payments/analytics/revenue`
- **Source:** `Endpoints/Analytics/GetRevenueAnalyticsEndpoint.cs` (`GetRevenueAnalyticsEndpoint`)
- **Purpose:** Daily/Academy/product revenue summary for a provider account and settlement currency.
- **Auth:** Analytics (`payments:ViewAnalytics` / `ViewPlatformAnalytics`; `TenantId` must be explicit for tenant-bound actor).
- **Request:** Query `ProviderAccountId: Guid` (required), `SettlementCurrency: string` (3 chars), `FromDay: DateOnly`, `ToDay: DateOnly` (`FromDay <= ToDay`), `TenantId: Guid?`, `ProductId: Guid?`.
- **Response:** `200 OK` `RevenueAnalyticsResponseDto { ProviderAccountId, SettlementCurrency, TenantId?, FromDay, ToDay, Rows: RevenueAnalyticsRowDto[], Totals: RevenuePartitionTotalsDto }`.
- **Notable errors:** `400` validation/`Analytics.InvalidDateRange`; `403` analytics permission/tenant scope; `404` `ProviderAccount.NotFound`.

### `GET /payments/analytics/transactions`
- **Source:** `Endpoints/Analytics/ListAnalyticsTransactionsEndpoint.cs` (`ListAnalyticsTransactionsEndpoint`)
- **Purpose:** Paginated analytics transaction listing for a provider account/settlement currency with optional date/status filters.
- **Auth:** Analytics (`payments:ViewAnalytics` tenant-scoped, `payments:ViewPlatformAnalytics`, or `payments:IssueRefund` on `az:platform:global:root`; explicit tenant required for tenant-bound actor).
- **Request:** Query `ProviderAccountId: Guid`, `SettlementCurrency: string` (3 chars), `TenantId: Guid?`, `FromDay: DateOnly?`, `ToDay: DateOnly?` (if both, `FromDay <= ToDay`), `Status: string?`, `Page: int = 1`, `PageSize: int = 25` (1–100).
- **Response:** `200 OK` `AnalyticsTransactionsResponseDto { ProviderAccountId, SettlementCurrency, TenantId?, Page, PageSize, TotalCount, Items: AnalyticsTransactionListItemDto[] }`.
- **Notable errors:** `400` validation/`Analytics.InvalidDateRange`; `403` analytics permission/tenant scope; `404` `ProviderAccount.NotFound`.

### `GET /payments/analytics/transactions/{PurchaseId:guid}`
- **Source:** `Endpoints/Analytics/GetAnalyticsTransactionDetailEndpoint.cs` (`GetAnalyticsTransactionDetailEndpoint`)
- **Purpose:** Drill-down joining provider transaction, ledger entries, webhook event metadata, refunds, disputes, and audit logs for a purchase.
- **Auth:** Analytics; `TenantId` optional and may fall back to the caller's claim tenant (`allowImplicitTenantClaim: true`).
- **Request:** Route `PurchaseId: guid`; query `TenantId: Guid?`.
- **Response:** `200 OK` `AnalyticsTransactionDetailDto { PurchaseId, TenantId, UserId, ProductId, PriceId, CheckoutSessionId, ItemTitle, ProviderAccountId, ProviderName, ExternalPaymentId, PresentmentAmount, PresentmentCurrency, SettlementAmount, SettlementCurrency, FxRate?, ProviderFee, CommissionShare, Status, PaidAt, RefundedAt?, ProviderTransaction, LedgerEntries[], WebhookEvents[], Refunds[], Disputes[], AuditLogs[] }`.
- **Notable errors:** `400` validation; `403` analytics permission/tenant scope; `404` `Purchase.NotFound`.

### `GET /payments/analytics/refund-rate`
- **Source:** `Endpoints/Analytics/GetRefundRateAnalyticsEndpoint.cs` (`GetRefundRateAnalyticsEndpoint`)
- **Purpose:** Cohort refund-rate report with provider capability metadata; excludes unapplied returns.
- **Auth:** Analytics (explicit tenant required for tenant-bound actor).
- **Request:** Query `ProviderAccountId: Guid`, `SettlementCurrency: string` (3 chars), `FromDay: DateOnly`, `ToDay: DateOnly` (`FromDay <= ToDay`), `TenantId: Guid?`, `ProductId: Guid?`.
- **Response:** `200 OK` `RefundRateAnalyticsResponseDto { ProviderAccountId, SettlementCurrency, TenantId?, FromDay, ToDay, ProviderName, SupportsProviderRefunds, CohortSemantics, ExcludesUnappliedReturns, TotalPurchaseCount, TotalGrossAmount, TotalRefundEventCount, TotalRefundedGrossAmount, NetRefundRateByAmount, RefundEventToPurchaseRatio, Products: RefundRateRowDto[] }`.
- **Notable errors:** `400` validation/`Analytics.InvalidDateRange`; `403` analytics permission/tenant scope; `404` `ProviderAccount.NotFound`.

### `GET /payments/analytics/top-products`
- **Source:** `Endpoints/Analytics/GetTopProductsAnalyticsEndpoint.cs` (`GetTopProductsAnalyticsEndpoint`)
- **Purpose:** Top-selling products ranked within a single `(ProviderAccountId, SettlementCurrency)` partition.
- **Auth:** Analytics (explicit tenant required for tenant-bound actor).
- **Request:** Query `ProviderAccountId: Guid`, `SettlementCurrency: string` (3 chars), `FromDay: DateOnly`, `ToDay: DateOnly` (`FromDay <= ToDay`), `TenantId: Guid?`, `Limit: int = 10` (1–100).
- **Response:** `200 OK` `TopProductsAnalyticsResponseDto { ProviderAccountId, SettlementCurrency, TenantId?, FromDay, ToDay, Limit, Items: TopProductRowDto[] { Rank, TenantId, ProductId, ProductTitle, PurchaseCount, GrossAmount, RefundedGrossAmount, NetGrossAmount, CommissionAmount, NetAcademyAmount, NetAcademyAfterRefundsAmount } }`.
- **Notable errors:** `400` validation/`Analytics.InvalidDateRange`; `403` analytics permission/tenant scope; `404` `ProviderAccount.NotFound`.

### `GET /payments/analytics/settlement-position`
- **Source:** `Endpoints/Analytics/GetSettlementPositionAnalyticsEndpoint.cs` (`GetSettlementPositionAnalyticsEndpoint`)
- **Purpose:** Live settleable-balance breakdown including ledger balance, pending/open refunds, holds, reserve, stale blocks, settled-to-date, and last settlement.
- **Auth:** Analytics; `TenantId` required in query; implicit claim fallback allowed when omitted, but validator requires non-empty effective tenant.
- **Request:** Query `TenantId: Guid` (required), `ProviderAccountId: Guid` (required), `SettlementCurrency: string` (3 chars, required).
- **Response:** `200 OK` `SettlementPositionAnalyticsDto { TenantId, ProviderAccountId, PayableAccountId, Currency, LedgerBalance, PendingRefundsPayable, OpenRefundRequestsPayable, ShortHoldAmount, RollingReserveAmount, UncoveredCaptureHoldAmount, SettleableBalance, IsAccountBlocked, AccountBlockReason?, EffectiveShortHoldDays, EffectiveReserveRate, EffectiveDisputeHoldDays, LastDailyReconciliationSyncedUntilUtc?, SettledToDate, LastSettlementRecordedAtUtc?, EvaluatedAtUtc }`.
- **Notable errors:** `400` validation; `403` analytics permission/tenant scope; `404` `Settlement.PayableAccountNotFound`, `Settlement.RoutePolicyMissing`.

### `POST /payments/analytics/rebuild`
- **Source:** `Endpoints/Analytics/RebuildProductDailyPurchasesEndpoint.cs` (`RebuildProductDailyPurchasesEndpoint`)
- **Purpose:** Triggers an on-demand rebuild of `ProductDailyPurchases` projections for a UTC day/range, optionally scoped by tenant and provider account.
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)` (not the analytics dual-permission helper).
- **Request:** Body `RebuildProductDailyPurchasesRequest { TenantId: Guid?, ProviderAccountId: Guid?, Day: DateOnly?, FromDay: DateOnly?, ToDay: DateOnly? }`; when both `FromDay` and `ToDay` are supplied, `FromDay <= ToDay`.
- **Response:** `200 OK` `RebuildProductDailyPurchasesResult { SlicesRebuilt, RowsWritten, MinDay?, MaxDay?, RefreshedAt }`.
- **Notable errors:** `400` `Analytics.InvalidDateRange`/validation; `403` permission.

## Webhooks

Provider-facing ingest endpoints are anonymous and externally callable; payment payloads are verified by provider signature/headers. The admin read/redrive endpoints require `payments:RunReconciliation`.

### `POST /payments/webhooks/stripe` — external Stripe-facing
- **Source:** `Endpoints/Webhooks/ReceiveStripeWebhookEndpoint.cs` (`ReceiveStripeWebhookEndpoint`)
- **Purpose:** Receives a Stripe event, verifies `Stripe-Signature` HMAC over the exact raw body (including timestamp tolerance), and durably ingests/deduplicates the event.
- **Auth:** Anonymous (`AllowAnonymous`); HMAC signature verification against configured Stripe webhook secret; provider account must be configured/matched.
- **Request:** Raw Stripe JSON body; headers including `Stripe-Signature`. Body capped at **2 MiB** (`413` when exceeded, checked by `Content-Length` and streaming).
- **Response:** `200 OK` `WebhookIngestResponse { EventId: Guid, IsNew: bool }`.
- **Notable errors:** `400` `Webhook.Payload` (invalid JSON/UTF-8/envelope), `Webhook.Envelope`, `Webhook.ProviderAccount`; `401` `Webhook.MissingSignature`, `Webhook.StaleSignature`, `Webhook.InvalidSignature`; `404` `Payments.ProviderCapabilityUnavailable` when Stripe event normalizer is not registered; `413` payload too large.
- **Conditional:** Requires registered Stripe event normalizer (`IProviderEventNormalizer`) and configured Stripe account/webhook secret.

### `POST /payments/webhooks/sham-cash/invoice` — external ShamCash-facing
- **Source:** `Endpoints/Webhooks/ReceiveShamCashInvoiceWebhookEndpoint.cs` (`ReceiveShamCashInvoiceWebhookEndpoint` via `ShamCashWebhookEndpointHelper`, callback event type `"invoice"`)
- **Purpose:** Receives ShamCash invoice webhook notifications, verifies ShamCash headers/signature over the raw body, and ingests/deduplicates the event.
- **Auth:** Anonymous (`AllowAnonymous`); ShamCash-specific signature/event headers and provider account checks in normalizer/handler.
- **Request:** Raw JSON body plus ShamCash headers; no explicit body-size limit in this endpoint.
- **Response:** `200 OK` `WebhookIngestResponse { EventId: Guid, IsNew: bool }`.
- **Notable errors:** `400` `Webhook.Payload`/`Webhook.Envelope`/`Webhook.ProviderAccount`/`Webhook.UnsupportedEventType`; `401` `Webhook.MissingEventId`/`Webhook.InvalidSignature`; `404` `Payments.ProviderCapabilityUnavailable` if ShamCash event normalizer is not registered.

### `POST /payments/webhooks/sham-cash/transactions` — external ShamCash-facing
- **Source:** `Endpoints/Webhooks/ReceiveShamCashTransactionsWebhookEndpoint.cs` (`ReceiveShamCashTransactionsWebhookEndpoint` via `ShamCashWebhookEndpointHelper`, callback event type `"transactions"`)
- **Purpose:** Receives ShamCash transaction batch webhook notifications, verifies headers/signature over the raw body, and ingests/deduplicates the event.
- **Auth:** Anonymous (`AllowAnonymous`); ShamCash-specific signature/event headers and provider account checks in normalizer/handler.
- **Request:** Raw JSON batch body plus ShamCash headers; no explicit body-size limit in this endpoint.
- **Response:** `200 OK` `WebhookIngestResponse { EventId: Guid, IsNew: bool }`.
- **Notable errors:** `400` `Webhook.Payload`/`Webhook.Envelope`/`Webhook.ProviderAccount`/`Webhook.UnsupportedEventType`; `401` `Webhook.MissingEventId`/`Webhook.InvalidSignature`; `404` `Payments.ProviderCapabilityUnavailable` if ShamCash event normalizer is not registered.

### `GET /payments/webhooks`
- **Source:** `Endpoints/Webhooks/ListWebhookEventsEndpoint.cs` (`ListWebhookEventsEndpoint`)
- **Purpose:** Lists webhook event metadata from `WebhookEvents` (never joins or loads `WebhookEventPayloads` blobs) so operators can discover pending, failed, or stuck events.
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)`.
- **Request:** Query `ProviderName: string?`, `State: string?` (`Pending | Processed | Duplicate | Failed | Skipped`), `FromUtc: DateTime?`, `ToUtc: DateTime?`, `Page: int = 1`, `PageSize: int = 25` (`1..100`).
- **Response:** `200 OK` `PagedResult<WebhookEventSummaryDto> { Id, ProviderName, ProviderAccountId?, ExternalEventId, EventType, ExternalObjectId?, SignatureVerified, Environment, Livemode?, DeliveryCount, ReceivedAt, ProcessedAt?, State }`.
- **Notable errors:** `400` `Payments.Pagination` / `Payments.DateRange` / `Webhook.State` / `ProviderName` validation; `403` permission.

### `GET /payments/webhooks/{EventId:guid}/payload`
- **Source:** `Endpoints/Webhooks/GetWebhookPayloadEndpoint.cs` (`GetWebhookPayloadEndpoint`)
- **Purpose:** Reads a pre-scrubbed webhook payload from the database (`Hot`/`Uploading`/`Redacted`) or from the SHA-256-verified S3 archive (`Archived`).
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)`.
- **Request:** Route `EventId: guid`.
- **Response:** `200 OK` `GetWebhookPayloadResponse { EventId, ProviderName, ArchiveState, Source, PayloadJson?, ArchiveObjectKey?, ContentHash?, RawContentHash?, ArchivedAt?, RedactedAt? }`.
- **Notable errors:** `403` permission; `404` `WebhookPayload.NotFound`; `410 Gone` custom body `WebhookArchiveExpiredResponse { Code, Message, ArchiveObjectKey?, ContentHash?, RawContentHash?, ArchivedAt? }` when archive object missing past `RetentionDays` (90-day default); `500` `{ code, message }` for `WebhookPayload.ArchiveObjectMissing` (missing within active retention/manifest incomplete) or `WebhookPayload.ArchiveCorrupted` (SHA-256 mismatch).
- **Conditional:** `Archived` reads require S3 archive configuration (`Payments:Archive:BucketName`); `Payments:Archive:Enabled` controls background archival, not this read path.

### `POST /payments/webhooks/{eventId}/redrive`
- **Source:** `Endpoints/Webhooks/RedriveWebhookEventEndpoint.cs` (`RedriveWebhookEventEndpoint`)
- **Purpose:** Re-enqueues a non-terminal webhook event for processing; returns `Enqueued=false` for already Processed/Duplicate/Skipped events.
- **Auth:** `AccessControl("payments:RunReconciliation", AppUrn)`.
- **Request:** Route `eventId` (bound to `RedriveWebhookEventRequest.EventId`; route has no `:guid` constraint).
- **Response:** `200 OK` `RedriveWebhookEventResponse { EventId, Enqueued: bool }`.
- **Notable errors:** `400` invalid id binding; `403` permission; `404` `Webhook.NotFound`.
