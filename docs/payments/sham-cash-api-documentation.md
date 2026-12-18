# ShamCash API Documentation

**Source:** [https://shamcash-api.com/en/docs](https://shamcash-api.com/en/docs), [Payment Integration Guide](https://shamcash-api.com/en/integration), and the official SDK reference ([Melchersman/shamcash](https://github.com/Melchersman/shamcash))  
**Purpose:** Complete HTTP API reference and Stripe-to-ShamCash integration guide for implementing **Payments Slice 3 (ShamCash)** in AlphaZero Learning Academy (see [`plans/payments/design.md`](../../plans/payments/design.md) and [`plans/payments/sham_cash_payments_transaction_flows.md`](../../plans/payments/sham_cash_payments_transaction_flows.md)).

> [!NOTE]
> **Platform Identity:** `shamcash-api.com` is an independent developer platform providing HTTP, invoice-matching, and webhook APIs over linked ShamCash wallet accounts. It is not the official ShamCash mobile application itself.

---

## 1. Mental Model: Stripe vs. ShamCash

If you are familiar with Stripe, ShamCash operates fundamentally differently because **ShamCash is a bank/wallet transfer rail, not a card-acquiring PSP**:

| Concept | Stripe | ShamCash (`shamcash-api.com`) | AlphaZero Slice 3 Impact |
|---|---|---|---|
| **Checkout flow** | Hosted Checkout Session collects card/wallet auth and settles automatically | **Hosted/Custom Exact Invoice** waits for a user-initiated transfer in the ShamCash app matching a `payment_note` or `sender_address` | `CreateCheckoutSession` creates a 30-min invoice (`hosted: true`, `order_id = CheckoutSessionId`, unpredictable single-use `payment_note`). |
| **Payment confirmation** | `checkout.session.completed` / `payment_intent.succeeded` | Invoice transitions to `completed` on **first matching transfer** — **even if the amount is partial or overpaid**! | Adapter MUST check `payment_result` / exactness (`amount == locked Price`, `currency == route currency`, `occurred_at` in `[created_at, expires_at)`). Partial/overpaid/late transfers route to **Unapplied Funds**, never Purchase. |
| **Customer identity** | `cus_...` Stripe Customer object | No Customer mirror; payers are identified by `sender_address` (32-char hex/string) or matched via `payment_note` | No payer mirror in AlphaZero; `sender_address` is recorded as metadata only. |
| **Currencies & Amounts** | Minor-unit integers (`5000` = `$50.00`) | **Major-unit decimals/strings** (e.g., `"50000"`, `"0.1"`). Currency IDs: `1 = USD`, `2 = SYP`, `3 = EUR` | Adapter converts major-unit decimal/string from ShamCash to AlphaZero's minor-unit `Money` carefully without floating-point loss. |
| **Ordinary Refunds** | `POST /v1/refunds` | **Not supported** by the API | `ShamCash` does NOT implement `IRefundProvider`. Normal refund endpoint rejects with support instructions; reversals happen via Maker/Checker support `PaymentReviewCase`. |
| **Disputes / Chargebacks** | Formal `charge.dispute.*` lifecycle | **Not supported** | Never create `Disputes` rows for ShamCash. |
| **Webhooks** | Single endpoint receiving typed `event` objects (`Stripe-Signature`) | **Single base URL** via `PUT /v1/webhook`; ShamCash appends `/transactions` and `/invoice` and sends **JSON arrays batched by `account_id`** | Mount two FastEndpoints routes under the configured base URL (`/transactions` and `/invoice`); verify `X-ShamCash-Signature` (`t=...,v1=...`) over exact raw bytes; deduplicate deliveries by `X-ShamCash-Event-ID` and cash movements by `(ProviderAccountId, transaction_id)`. |
| **Reconciliation / Polling** | High rate limits; Balance Transactions API | **Strict 6 req/min per `account_id`** on account/balance/transaction reads; webhooks poll ~10s (active invoice) / ~30s (general) | Shared background polling/reconciler must respect `6 req/min` and `429 Retry-After`. |
| **Account Session Health** | API keys stay valid until revoked | Linked wallet session can expire (`provider_session_status: "expired"`) AND each linked account requires an active paid subscription (`$2/30 days`) | Monitor `status`, `subscription_expires_at`, and `provider_session_status` for Provider Health (`SHAMCASH_SESSION_EXPIRED`, `PAID_SUBSCRIPTION_REQUIRED`, `SUBSCRIPTION_UNAVAILABLE`). |

---

## 2. Base URL, Authentication & Global Conventions

### Base URL
```text
https://api.shamcash-api.com/v1
```
All endpoint paths in this document are relative to this base URL.

### Authentication
Include your platform API token (created in the `shamcash-api.com` dashboard) on every request:
```http
Authorization: Bearer <api_token>
Accept: application/json
```
- Tokens are opaque secrets — **never** expose them in browser/client code or logs.
- Missing, invalid, or revoked tokens return `status: "error"` with `AUTH_MISSING` or `AUTH_INVALID` (`401`).
- **Token Permissions:** Read endpoints (`/accounts`, `/balances`, `/transactions`, `/plans`, `/invoices`, `/account-lookup`, `/webhook`) work with standard tokens. Account-linking and subscription mutations (`/link-sessions`, `DELETE /accounts/{id}`, `/trial`, `/subscription`) require **Account and subscription controls via API** enabled on the API-token page; otherwise they fail with `403 API_MANAGEMENT_DISABLED`.

### Content Types & Caching
- Requests with bodies use `Content-Type: application/json`.
- Responses return `application/json`, **except** `GET /link-sessions/{link_session_id}/qr`, which returns `image/png`.
- Linking QR responses include `Cache-Control: no-store` — never log or publicly cache login QR payloads.

### Versioning
- Current major version is `v1`. Breaking changes will be introduced under `v2`, `v3`, etc.

### Currencies
| `currency.id` (`coin_id`) | `currency.code` | Notes |
|---|---|---|
| `1` | `USD` | US Dollar (also used for `shamcash-api.com` platform wallet billing) |
| `2` | `SYP` | Syrian Pound |
| `3` | `EUR` | Euro *(disabled in AlphaZero MVP unless explicitly approved)* |

### Time Zones
- For `GET /transactions` query parameters `start_at` and `end_at`, values without an explicit offset are interpreted in **`Asia/Damascus`** (`+03:00`).
- Date-only `end_at` (`YYYY-MM-DD`) includes the entire day (`23:59:59` Damascus time).
- Returned timestamps (e.g., `occurred_at`, `created_at`, `expires_at`, `paid_at`, `subscription_expires_at`) are ISO 8601 strings with explicit timezone offset (e.g., `2026-11-07T15:03:00+03:00`).

### Rate Limits & Polling Guidance
- **Per-account read limit:** **6 requests per minute per linked ShamCash `account_id`** (keyed by `account_id`, not platform user ID).
- Applies to `GET /accounts/{account_id}`, `GET /balances`, and `GET /transactions`.
- Exceeding the limit returns HTTP `429` (`RATE_LIMIT_EXCEEDED`), optionally with a `Retry-After` header (seconds).
- Platform guidance: use **one shared polling worker per linked account** (~every 12 seconds), not per customer/checkout.
- On the ShamCash API server side, the account worker checks roughly every **10 seconds** when an invoice is active and every **30 seconds** for the general webhook, subject to the account's rate limit and upstream availability.

### Platform Pricing & Subscriptions (Operational Context)
- Each linked ShamCash account requires its own subscription:
  - **Free Trial:** `$0` for 1 day (one-time per account; tests balances and incoming transfers).
  - **Monthly Plan:** `$2` per account for 30 days (balances, incoming transfers, webhooks, and **invoices** — invoice creation/verification/webhooks require an **active paid** subscription, not just a trial).

---

## 3. Response Envelope & Error Codes

### Top-Level Response Envelope
Every JSON endpoint returns:
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": {}
}
```

| Field | Type | Description |
|---|---|---|
| `status` | `string` | `"success"` or `"error"` |
| `code` | `string` | Machine-readable outcome code (use this for branching logic) |
| `message` | `string` | Human-readable summary (may be Arabic or English; use for logging/display) |
| `data` | `mixed` | Endpoint payload on success; typically `null` or `[]` on error |

**Success codes** include `SUCCESS` as well as lifecycle-specific codes: `LINK_SESSION_CREATED`, `LINK_PENDING`, `LINK_SUCCESS`, `ACCOUNT_REMOVED`, `TRIAL_STARTED`, `SUBSCRIPTION_ACTIVATED`, `AUTO_RENEW_UPDATED`, `SUBSCRIPTION_CANCELLED`.

### Example Error Response
```json
{
  "status": "error",
  "code": "SUBSCRIPTION_UNAVAILABLE",
  "message": "لا يوجد اشتراك فعّال لهذا الحساب. جدّد الاشتراك من لوحة التحكم للمتابعة.",
  "data": null
}
```
Other `message` variants for `SUBSCRIPTION_UNAVAILABLE`:
- `"The subscription for this account ended on 2026-01-01. Renew on shamcash-api.com to continue."`
- `"This ShamCash link is inactive. Reactivate it in your dashboard to continue."`
- `"No subscription is associated with this account."`

### Complete Error & Status Code Catalog

> [!IMPORTANT]
> Exact HTTP status codes for a given `code` may be tuned per deployment. Always branch on **`status`** and **`code`**, not HTTP status alone.

| `code` | Typical HTTP | Meaning & Handling |
|---|---|---|
| `SUCCESS` | `200` / `201` / `202` | Request completed (or accepted for async verify). |
| `VALIDATION_ERROR` | `422` (or `400`) | Malformed/conflicting parameters (e.g., invalid date format, reversed date range, >200 `transaction_ids`, invalid `coin_id`). |
| `AUTH_MISSING` | `401` | Missing `Authorization` header or empty Bearer token. |
| `AUTH_INVALID` | `401` | Token unknown, expired, or revoked (or provider auth failure during linking). |
| `FORBIDDEN` | `403` | Token valid but caller lacks permission. |
| `API_MANAGEMENT_DISABLED` | `403` | Enable account & subscription management on the API-token page before calling link/subscription mutations. |
| `SUBSCRIPTION_UNAVAILABLE` | `403` | Linked account has no active subscription or trial, subscription expired, or link is inactive. |
| `PAID_SUBSCRIPTION_REQUIRED` | `403` | Operation (e.g., `POST /invoices`, `POST /invoices/{id}/verify`) requires an active **paid** subscription (trial is insufficient). |
| `SHAMCASH_SESSION_EXPIRED` | `401` / `403` / `409` | The linked ShamCash wallet session expired. Re-link the same wallet via `POST /link-sessions` with `target_account_id`. |
| `NOT_FOUND` | `404` | Generic resource not found (e.g., unknown linking session or owned by another user). |
| `ACCOUNT_NOT_FOUND` | `404` | `account_id` unknown or owned by another platform user. |
| `PLAN_NOT_FOUND` | `404` | Requested subscription `plan_id` does not exist or is inactive. |
| `INVOICE_NOT_FOUND` | `404` | Invoice not found for this token. |
| `ADDRESS_NOT_FOUND` | `404` | ShamCash could not find the queried 32-character address. |
| `IDEMPOTENCY_KEY_REQUIRED` | `400` | `POST /accounts/{account_id}/subscription` requires an `Idempotency-Key` header. |
| `LINK_FAILED` | `400` | Linking failed, re-link scanned a different wallet than `target_account_id`, or account was removed. |
| `INSUFFICIENT_BALANCE` | `400` | Platform USD wallet cannot cover the subscription purchase or paid account lookup fee. |
| `IDEMPOTENCY_KEY_REUSED` | `409` | Subscription `Idempotency-Key` was already used with different account, plan, or period parameters. |
| `IDEMPOTENCY_CONFLICT` | `409` | Invoice `Idempotency-Key` was already used with different invoice parameters. |
| `LINK_QR_UNAVAILABLE` | `409` | QR image is unavailable after approval/completion, or session predates PNG support. |
| `TRIAL_ALREADY_USED` | `409` | Linked account already used its one-time free trial. |
| `SUBSCRIPTION_ALREADY_ACTIVE` | `409` | Cannot start trial while a trial or paid subscription is active. |
| `SUBSCRIPTION_NOT_ACTIVE` | `409` | Cannot cancel subscription because none is active. |
| `PAYMENT_NOTE_IN_USE` | `409` | `payment_note` is already used by another **active** invoice on the same receiving account. |
| `SENDER_ALREADY_AWAITED` | `409` | An active invoice already awaits this `sender_address` on the same receiving account. |
| `INVOICE_VERIFICATION_CLOSED` | `409` | Manual `transaction_id` verification is unavailable for this invoice (e.g., already closed/completed/expired or sender-address invoice). |
| `RECEIVER_ADDRESS_UNAVAILABLE` | `409` | Linked receiving account address could not be resolved/is unavailable. |
| `LINK_EXPIRED` | `410` | Linking session scan window (600s) expired. Create a new session. |
| `UNSAFE_WEBHOOK_DESTINATION` | `422` | Webhook URL must resolve to a public HTTPS address on port 443 without a query string. |
| `RATE_LIMIT_EXCEEDED` | `429` | Too many requests (>6 req/min per `account_id`). Respect `Retry-After` header. |
| `INTERNAL_ERROR` | `500` | Unexpected server error. |
| `FETCH_FAILED` | `502` | Upstream or internal data fetch failed; safe to retry with backoff. |
| `UPSTREAM_UNAVAILABLE` | `502` | Upstream ShamCash request failed or pagination cursor exhausted; retry with backoff. |
| `ACCOUNT_LOOKUP_UNAVAILABLE` | `503` | Shared ShamCash session is temporarily unavailable for paid lookups (when `account_id` is omitted). |

---

## 4. Core Endpoints: Accounts, Balances & Transactions

### 4.1 `GET /accounts` — List Linked Accounts (or Lookup by Query Param)
Returns ShamCash accounts linked to the authenticated platform user.

**Query Parameters**
| Name | Type | Required | Description |
|---|---|---|---|
| `account_id` | `string` | No | Optional linked account ID. When provided, `data` is a **single account object**. When omitted, `data` is an **array** of account objects. |

**Response (`200 SUCCESS`)**
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": [
    {
      "id": "acc_01hqy8k2example",
      "name": "AlphaZero Store",
      "email": "wallet@example.com",
      "phone": "+963...",
      "address": "0123456789abcdef0123456789abcdef",
      "qr_payload": "0123456789abcdef0123456789abcdef",
      "status": "active",
      "subscription_type": "paid",
      "auto_renew": true,
      "provider_session_status": "valid",
      "subscription_expires_at": "2026-12-31T23:59:59+03:00"
    }
  ]
}
```

**Account Object Fields**
| Field | Type | Description |
|---|---|---|
| `id` | `string` | Stable platform identifier for this linked account |
| `name` | `string` | Account display name |
| `email` | `string` | Email on file |
| `phone` | `string` | Phone on file |
| `address` | `string \| null` | 32-character plain ShamCash receiving address (`null` if not resolved yet; API attempts to fetch/cache from ShamCash settings) |
| `qr_payload` | `string \| null` | Exact same plain receiving address as `address` (never JSON; differs from login QR) |
| `status` | `string` | `"active"` (subscription/trial current) or `"inactive"` (expired/disabled; reads return `SUBSCRIPTION_UNAVAILABLE`) |
| `subscription_type` | `string \| null` | `"trial"`, `"paid"`, or `null` |
| `auto_renew` | `boolean` | Whether platform attempts auto-renewal at period end |
| `provider_session_status` | `string` | `"valid"` or `"expired"` (if `"expired"`, reads return `SHAMCASH_SESSION_EXPIRED`; re-link same wallet) |
| `subscription_expires_at` | `string \| null` | ISO 8601 expiry with Damascus offset, or `null` |

**Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `RATE_LIMIT_EXCEEDED`, `FETCH_FAILED`, `INTERNAL_ERROR`.

---

### 4.2 `GET /accounts/{account_id}` — Get Single Account Details
Returns one public account object directly in `data` (not wrapped in an array).

- **Path Parameter:** `account_id` (`string`, required).
- **Rate Limit:** Shares the **6 requests/minute** per-account limit.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `ACCOUNT_NOT_FOUND` (`404`), `RATE_LIMIT_EXCEEDED`, `INTERNAL_ERROR`.

---

### 4.3 `GET /balances` — Get Account Balances
Returns current balance and blocked/held amount per currency for a linked account.

**Query Parameters**
| Name | Type | Required | Description |
|---|---|---|---|
| `account_id` | `string` | No* | Account ID from `GET /accounts`. Optional if the token owner has **only 1** linked account; **required** if multiple accounts are linked. |

**Response (`200 SUCCESS`)**
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": {
    "account_id": "acc_01hqy8k2example",
    "balances": [
      {
        "currency": { "id": 1, "code": "USD" },
        "balance": 0.0,
        "blocked": 0.0
      }
    ]
  }
}
```
> [!WARNING]
> **Schema Note to Verify in Sandbox:** The live web documentation (`/en/docs`) shows the field named `"balance"`, whereas the GitHub `ShamCash-API-Docs.md` and Python SDK (`models.py`) use `"available"` (`balances[].available`, falling back to `0` if absent). Your JSON parser in Slice 3 should support reading `available` with fallback to `balance` (or verify exact wire payload during the sandbox smoke gate).

**Errors:** `VALIDATION_ERROR`, `AUTH_MISSING`, `AUTH_INVALID`, `ACCOUNT_NOT_FOUND`, `SUBSCRIPTION_UNAVAILABLE`, `SHAMCASH_SESSION_EXPIRED`, `UPSTREAM_UNAVAILABLE`, `RATE_LIMIT_EXCEEDED`, `FETCH_FAILED`, `INTERNAL_ERROR`.

---

### 4.4 `GET /transactions` — Query Incoming Transactions
Returns **incoming** (received) transactions for a single linked account, with optional filters.

> [!NOTE]
> `GET /transactions` returns **incoming** transfers only. In contrast, the `POST <webhook>/transactions` callback delivers both `incoming` and `outgoing` transfers (`direction: "incoming" | "outgoing"`). Keep this distinction in mind for Slice 3 reconciliation vs. outgoing settlement/reversal tracking.

**Query Parameters (in logical order)**
| # | Parameter | Type | Required | Description |
|---|---|---|---|---|
| 1 | `account_id` | `string` | No* | Linked account ID. Required if user has multiple accounts; optional if user has only 1. |
| 2 | `start_at` | `string` | No | Inclusive lower bound (`YYYY-MM-DD` or ISO 8601 datetime). `Asia/Damascus` assumed if no offset. |
| 3 | `end_at` | `string` | No | Inclusive upper bound (same format rules). Date-only includes the full day (`23:59:59`). Omit for current time; future values are capped at now. |
| 4 | `transaction_ids` | `string` | No | Comma-separated numeric IDs (`transaction_ids=1,2`) OR repeated query param (`transaction_ids=1&transaction_ids=2`). Maximum **200** distinct IDs. |
| 5 | `coin_id` | `integer` | No | Currency filter: `1` = `USD`, `2` = `SYP`, `3` = `EUR`. Omit for all currencies. |
| 6 | `limit` | `integer` | No | Max transactions to return. **Default: `20`**. Server enforces max (e.g., `200`). |

**Filtering & Pagination Rules**
1. Scoped to the resolved `account_id`.
2. `start_at` / `end_at` filter `occurred_at` (converted to `Asia/Damascus`).
3. `coin_id` filters currency.
4. `transaction_ids` intersects with the above filters. If no ID matches, `data.transactions` is `[]` and the response is still `200 SUCCESS` (safe for idempotent "check these IDs" lookups).
5. `limit` is applied **last** (newest first within the filtered set).
6. **Completeness guarantee:** Date/ID lookups use the provider's filtered-log endpoint; requests without date/ID selection use recent history. If pagination fails (missing/repeating cursor, invalid response, or traversal budget exhausted), the API returns **`502 UPSTREAM_UNAVAILABLE`** rather than silently returning partial search results.

**Response (`200 SUCCESS`)**
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": {
    "account_id": "acc_01hqy8k2example",
    "transactions": [
      {
        "transaction_id": 184627893,
        "amount": 0.1,
        "currency": { "id": 1, "code": "USD" },
        "occurred_at": "2026-04-16T01:22:21+03:00",
        "receiver_name": "AlphaZero Store",
        "sender_name": "Student Name",
        "sender_address": "a123456789abcdef0123456789abcdef",
        "note": "order-842"
      }
    ]
  }
}
```

**Transaction Fields**
| Field | Type | Description |
|---|---|---|
| `transaction_id` | `integer` | Unique numeric ShamCash transaction ID *(note: returned as integer here, string in `/invoices` & webhooks)* |
| `amount` | `number` | Received amount *(number here, string in `/invoices` & webhooks)* |
| `currency` | `object` | `{ "id": int, "code": string }` |
| `occurred_at` | `string` | ISO 8601 timestamp with offset |
| `receiver_name` | `string` | Display name of your receiving linked account |
| `sender_name` | `string` | Display name of the sender |
| `sender_address` | `string` | Opaque 32-char address identifier of the sender |
| `note` | `string` | Transfer payment note (`""` if empty) |

**Errors:** `VALIDATION_ERROR`, `AUTH_MISSING`, `AUTH_INVALID`, `ACCOUNT_NOT_FOUND`, `SUBSCRIPTION_UNAVAILABLE`, `SHAMCASH_SESSION_EXPIRED`, `UPSTREAM_UNAVAILABLE`, `RATE_LIMIT_EXCEEDED`, `FETCH_FAILED`, `INTERNAL_ERROR`.

---

## 5. Invoices & Payment Matching (Slice 3 Checkout Core)

### How ShamCash Invoice Matching Works
1. **Two mutually exclusive matching modes** (`match_by`):
   - **`payment_note` (AlphaZero MVP standard):** You generate an unpredictable, single-use `payment_note` and instruct the student to enter it in the transfer note. Must be unique among all currently active invoices on that receiving `account_id`.
   - **`sender_address`:** You collect/validate the student's 32-character ShamCash address (via `GET /account-lookup`) and pass `sender_address`. The student transfers without typing a note. Only one active invoice can await a given `sender_address` on the same receiver.
2. **Collision precedence:** If a transfer matches both an active `payment_note` invoice and an active `sender_address` invoice on the same receiver, **`payment_note` wins**.
3. **Single-use transaction rule:** Each ShamCash `transaction_id` can close **at most one** invoice.
4. **Window rule:** A transfer must occur strictly inside the invoice window (`created_at < occurred_at < expires_at`). Default expiry is **30 minutes** (configurable `1–60` minutes). A valid in-window transfer can still be discovered and matched after `expires_at` if ShamCash reports it late.
5. **Single-transfer completion (`payment_result`):** An invoice starts as `pending` (`active: true`). **The first matching transfer immediately closes the invoice as `status: "completed"`, `active: false`**, even if the paid amount does not equal the expected amount:
   - `exact` — received amount equals expected `amount`.
   - `partial` — received amount is less than expected `amount` (**still sets `status: "completed"`!**).
   - `overpaid` — received amount exceeds expected `amount`.
   - `received` — transfer arrived on an open-amount invoice (created without `amount`).
   - `null` — no matched payment yet.

> [!CAUTION]
> **Critical for AlphaZero Exactness:** Because ShamCash marks a `partial` or `overpaid` invoice as `status: "completed"`, AlphaZero MUST NEVER treat `status == "completed"` as "Paid Purchase"! Always verify `payment_result == "exact"` AND independently assert exact `amount`, `currency`, `occurred_at` window, and `UNIQUE(ProviderAccountId, ExternalTransactionId)`.

---

### 5.1 `POST /invoices` — Create an Invoice
Creates an invoice waiting for one incoming transfer on a linked account with an **active paid subscription**.

**Headers**
| Header | Required | Description |
|---|---|---|
| `Authorization` | Yes | `Bearer <api_token>` |
| `Content-Type` | Yes | `application/json` |
| `Idempotency-Key` | Recommended | Unique key (e.g., `CheckoutSessionId`). Reusing the same key + body replays the existing invoice (`HTTP 200`); reusing with a different body returns `409 IDEMPOTENCY_CONFLICT`. |

**Request Body (JSON)**
| Field | Type | Required | Description |
|---|---|---|---|
| `account_id` | `string` | If multiple accounts | Linked receiving account ID with active paid subscription. |
| `payment_note` | `string` | Choose one (`payment_note` or `sender_address`) | Exact text payer enters in note (max 255 chars). Must be distinct among active invoices on this receiver. |
| `sender_address` | `string` | Choose one (`payment_note` or `sender_address`) | Payer's 32-character ShamCash address. |
| `amount` | `decimal` / `string` | No (Yes for AlphaZero) | Expected amount (major units, e.g., `"50000"`). Omit to accept any amount. |
| `currency` | `string` | Required with `amount` | `"SYP"`, `"USD"`, or `"EUR"`. Also filters eligible incoming transfers. |
| `expires_in_minutes` | `integer` | No | `1–60` minutes. Default: `30`. |
| `hosted` | `boolean` | No | Set `true` to generate `payment_url` (hosted page with QR & instructions). |
| `order_id` | `string` | No | Merchant's order ID (`CheckoutSessionId` in AlphaZero); echoed in invoice & webhooks. |
| `store_name` | `string` | No | Optional checkout branding display name. |
| `store_logo` | `string` | No | Optional branding logo as a PNG, JPEG, or WebP `data:` URL under 50 KB. |

**Response (`201 Created` on new, `200 OK` on idempotent replay)**
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": {
    "invoice_id": "inv_example",
    "status": "pending",
    "active": true,
    "created_at": "2026-11-07T15:00:00+03:00",
    "expires_at": "2026-11-07T15:30:00+03:00",
    "paid_at": null,
    "amount": "50000",
    "currency": "SYP",
    "amount_paid": "0",
    "amount_remaining": "50000",
    "total_received": "0",
    "overpaid_amount": "0",
    "totals": {},
    "payment_count": 0,
    "requires_review": false,
    "payment_note": "order-842",
    "match_by": "payment_note",
    "receiver_address": "0123456789abcdef0123456789abcdef",
    "receiver_name": "Example Store",
    "store_name": "Example Store",
    "payment_result": null,
    "account_id": "acc_example",
    "sender_address": null,
    "order_id": null,
    "payment_url": "https://shamcash-api.com/pay/example",
    "store_logo_configured": false
  }
}
```
**Key Response Fields:**
- `invoice_id` — Save as `ExternalCheckoutId` in AlphaZero.
- `payment_url` — Hosted checkout link (or `null` if `hosted` is false). Return to student; do not persist per AlphaZero design.
- `receiver_address` / `receiver_name` — Receiver wallet details if rendering custom UI.

**Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `RATE_LIMIT_EXCEEDED`, `ACCOUNT_NOT_FOUND`, `PAID_SUBSCRIPTION_REQUIRED`, `RECEIVER_ADDRESS_UNAVAILABLE`, `SHAMCASH_SESSION_EXPIRED`, `PAYMENT_NOTE_IN_USE`, `SENDER_ALREADY_AWAITED`, `IDEMPOTENCY_CONFLICT`.

---

### 5.2 `GET /invoices/{invoice_id}` — Get Invoice Status
Reads current status, matched transfer (`payment`), and latest manual verification (`verification`). Works with or without webhooks.

**Path Parameter:** `invoice_id` (`string`, required).

**Response (`200 SUCCESS`)**
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": {
    "invoice_id": "inv_example",
    "status": "completed",
    "active": false,
    "created_at": "2026-11-07T15:00:00+03:00",
    "expires_at": "2026-11-07T15:30:00+03:00",
    "paid_at": "2026-11-07T15:03:05+03:00",
    "amount": "50000",
    "currency": "SYP",
    "amount_paid": "20000",
    "amount_remaining": "30000",
    "total_received": "20000",
    "overpaid_amount": "0",
    "totals": {
      "SYP": "20000"
    },
    "payment_count": 1,
    "requires_review": false,
    "payment_note": "order-842",
    "match_by": "payment_note",
    "receiver_address": "0123456789abcdef0123456789abcdef",
    "receiver_name": "Example Store",
    "store_name": "Example Store",
    "payment_result": "partial",
    "account_id": "acc_example",
    "sender_address": null,
    "order_id": null,
    "payment_url": "https://shamcash-api.com/pay/example",
    "store_logo_configured": false,
    "payment": {
      "transaction_id": "8312431",
      "amount": "20000",
      "currency": "SYP",
      "occurred_at": "2026-11-07T15:03:00+03:00",
      "sender_address": "a123456789abcdef0123456789abcdef",
      "matched_by": "payment_note"
    },
    "verification": null
  }
}
```

**Status & Result Fields**
| Field | Values / Description |
|---|---|
| `status` | `"pending"`, `"completed"`, `"expired"`, or `"cancelled"` |
| `active` | `true` while awaiting payment, `false` once terminal |
| `payment_result` | `"partial"`, `"exact"`, `"overpaid"`, `"received"`, or `null` |
| `payment` | `null` or object containing `{ transaction_id (string), amount (string), currency, occurred_at, sender_address, matched_by }` |
| `verification` | Latest submitted `POST /verify` check object (`transaction_id`, `status`, `reason`, `expires_at`), or `null` |

**Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `RATE_LIMIT_EXCEEDED`, `INVOICE_NOT_FOUND`.

---

### 5.3 `POST /invoices/{invoice_id}/verify` — Manual Verification (Forgotten Note)
Submits a numeric ShamCash `transaction_id` for a `payment_note`-based invoice when the payer forgot to include the note. (Note: on hosted checkout, the payer can also submit this directly on `payment_url`. Sender-address invoices use automatic matching only.)

**Path Parameter:** `invoice_id` (`string`, required)  
**Request Body (JSON):**
```json
{
  "transaction_id": "8312431"
}
```
(`transaction_id`: `numeric string`, required)

**Response (`202 Accepted`)**
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": {
    "transaction_id": "8312431",
    "status": "pending",
    "reason": null,
    "expires_at": "2026-11-07T15:05:00+03:00"
  }
}
```
Poll `GET /invoices/{invoice_id}` (or wait for webhook) for the outcome in `verification`:
- `pending` — currently checking against ShamCash.
- `verified` — matched and applied to the invoice.
- `not_found` — transaction is old, already used, outside window, wrong currency/receiver, or otherwise ineligible.

**Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `RATE_LIMIT_EXCEEDED`, `INVOICE_NOT_FOUND`, `INVOICE_VERIFICATION_CLOSED` (`409`), `PAID_SUBSCRIPTION_REQUIRED`, `RECEIVER_ADDRESS_UNAVAILABLE`.

---

### 5.4 `GET /account-lookup` — Look Up a ShamCash Address
Retrieves public recipient details (the masked confirmation shown when adding a recipient in ShamCash).

**Query Parameters**
| Name | Type | Required | Description |
|---|---|---|---|
| `account_address` | `string` | Yes | 32-character ShamCash address to inspect |
| `account_id` | `string` | No | Supply a linked account ID with an active subscription for **free** lookup. Omit to use the platform's shared session (charges configured lookup fee to platform USD wallet; upstream failures are free, `ADDRESS_NOT_FOUND` still incurs fee). |

**Response (`200 SUCCESS`)**
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": {
    "account_address": "0123456789abcdef0123456789abcdef",
    "owner_name": "Example Store",
    "is_verified": true,
    "created_at": "18/05/2025",
    "masked_account_number": "************1234"
  }
}
```

**Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `RATE_LIMIT_EXCEEDED`, `ACCOUNT_NOT_FOUND`, `SUBSCRIPTION_UNAVAILABLE`, `SHAMCASH_SESSION_EXPIRED`, `ADDRESS_NOT_FOUND` (`404`), `INSUFFICIENT_BALANCE` (`400`), `UPSTREAM_UNAVAILABLE`, `ACCOUNT_LOOKUP_UNAVAILABLE` (`503`).

---

## 6. Webhooks & Signature Verification

### 6.1 `PUT /webhook` — Register / Update Webhook Base URL
Configures **one public HTTPS base URL** for your platform account. ShamCash appends `/transactions` and `/invoice` to this base URL. Delivery covers linked accounts with an **active paid subscription**.

**Request Body (JSON)**
```json
{
  "url": "https://store.example/shamcash"
}
```
- Must be a public **HTTPS** URL on **port 443** without a query string.

**Response (`200 SUCCESS`)**
```json
{
  "status": "success",
  "code": "SUCCESS",
  "message": "تمت العملية بنجاح.",
  "data": {
    "url": "https://store.example/shamcash",
    "signing_secret": "example_signing_secret"
  }
}
```
- **Secret rotation rule:** Calling `PUT /webhook` with the **same URL** returns the **same** `signing_secret`. Changing the URL generates a **new** `signing_secret`. Store it securely (e.g., KeyVault).

**Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `RATE_LIMIT_EXCEEDED`, `UNSAFE_WEBHOOK_DESTINATION` (`422`).

---

### 6.2 `DELETE /webhook` — Unset Webhook
Stops webhook deliveries (`data: { "url": null }`). Invoice matching and `GET /invoices/{id}` / `GET /transactions` polling remain available.

**Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `RATE_LIMIT_EXCEEDED`.

---

### 6.3 Callback Route 1: `POST <base_url>/transactions`
Delivers **incoming and outgoing** transfers observed since the webhook URL was enabled, within a **rolling two-day window**. Reading `GET /v1/transactions` has no effect on webhook delivery. Empty batches are skipped.

**Payload Shape (JSON Array grouped by `account_id`)**
```json
[
  {
    "account_id": "acc_example",
    "transactions": [
      {
        "transaction_id": "8312431",
        "direction": "incoming",
        "amount": "20000",
        "currency": "SYP",
        "payment_note": "order-842",
        "peer_address": "a123456789abcdef0123456789abcdef",
        "occurred_at": "2026-11-07T15:03:00+03:00"
      }
    ]
  }
]
```

| Field | Type | Description |
|---|---|---|
| `account_id` | `string` | Linked receiving/sending platform account ID |
| `transactions[].transaction_id` | `string` | Numeric ShamCash transaction ID as string |
| `transactions[].direction` | `string` | `"incoming"` or `"outgoing"` |
| `transactions[].amount` | `string` | Transfer amount as decimal string |
| `transactions[].currency` | `string` | Currency code (`"SYP"`, `"USD"`, `"EUR"`) |
| `transactions[].payment_note` | `string \| null` | Payment note attached to transfer |
| `transactions[].peer_address` | `string` | Counterparty's 32-char ShamCash address |
| `transactions[].occurred_at` | `string` | ISO 8601 timestamp with offset |

---

### 6.4 Callback Route 2: `POST <base_url>/invoice`
Delivers invoice state changes (payment matched, expiry, or cancellation), grouped by `account_id`. Empty batches are skipped.

**Payload Shape (JSON Array grouped by `account_id`)**
```json
[
  {
    "account_id": "acc_example",
    "invoices": [
      {
        "invoice_id": "inv_example",
        "status": "completed",
        "active": false,
        "created_at": "2026-11-07T15:00:00+03:00",
        "expires_at": "2026-11-07T15:30:00+03:00",
        "paid_at": "2026-11-07T15:03:05+03:00",
        "amount": "50000",
        "currency": "SYP",
        "amount_paid": "20000",
        "amount_remaining": "30000",
        "total_received": "20000",
        "overpaid_amount": "0",
        "totals": {
          "SYP": "20000"
        },
        "payment_count": 1,
        "requires_review": false,
        "payment_note": "order-842",
        "match_by": "payment_note",
        "receiver_address": "0123456789abcdef0123456789abcdef",
        "payment_result": "partial",
        "account_id": "acc_example",
        "order_id": null,
        "payment": {
          "transaction_id": "8312431",
          "amount": "20000",
          "currency": "SYP",
          "occurred_at": "2026-11-07T15:03:00+03:00",
          "sender_address": "a123456789abcdef0123456789abcdef",
          "matched_by": "payment_note"
        }
      }
    ]
  }
]
```
> [!NOTE]
> Notice that a single transfer matching an invoice triggers **both** a delivery on `<base_url>/transactions` and a delivery on `<base_url>/invoice`, each with its own `X-ShamCash-Event-ID`. Deduplicate deliveries on `("sham-cash", X-ShamCash-Event-ID)` and deduplicate financial movements on `(ProviderAccountId, transaction_id)`.

---

### 6.5 Webhook Signature & Delivery Verification

**Required Request Headers**
- `X-ShamCash-Signature`: Format `t=<unix_seconds>,v1=<64_lowercase_hex_chars>`
  - Regex: `^t=(\d+),v1=([0-9a-f]{64})$`
- `X-ShamCash-Event-ID`: Stable delivery ID (reused across retries of the same delivery).

**Verification Algorithm**
1. Read the **exact raw request body bytes** before any JSON parsing/re-serialization.
2. Require `X-ShamCash-Event-ID` and `X-ShamCash-Signature`.
3. Parse `t` (Unix timestamp in seconds) and `v1` (64-char hex digest).
4. Enforce replay tolerance: `|floor(now_ms / 1000) - Number(t)| <= 300` (5 minutes).
5. Compute `HMAC-SHA256` with `signing_secret` (UTF-8) over:
   ```text
   <t> + "." + <rawBodyBytes>
   ```
6. Compare the computed 32-byte digest with `Buffer.from(v1, "hex")` using a **constant-time** comparison (`CryptographicOperations.FixedTimeEquals` in .NET / `timingSafeEqual` in Node.js).
7. Return `401` on invalid/missing/stale signature before touching the database.
8. Persist the verified delivery (`X-ShamCash-Event-ID`) and enqueue async processing atomically, then return `2xx` (`204` or `200`).

**Official Node.js Reference Implementation**
```javascript
import { createHmac, timingSafeEqual } from "node:crypto";

function isValidWebhook(rawBody, signature, secret) {
  const parts = /^t=(\d+),v1=([0-9a-f]{64})$/.exec(signature ?? "");
  if (!parts || !secret) return false;
  const [, timestamp, digest] = parts;
  if (Math.abs(Math.floor(Date.now() / 1000) - Number(timestamp)) > 300) return false;
  const expected = createHmac("sha256", secret)
    .update(timestamp + ".").update(rawBody).digest();
  return timingSafeEqual(expected, Buffer.from(digest, "hex"));
}

// Mount at both callback routes below the configured base URL.
export async function POST(request) {
  const rawBody = Buffer.from(await request.arrayBuffer());
  const signature = request.headers.get("X-ShamCash-Signature");
  const eventId = request.headers.get("X-ShamCash-Event-ID");
  if (!eventId || !isValidWebhook(rawBody, signature, process.env.SHAMCASH_WEBHOOK_SECRET)) {
    return new Response(null, { status: 401 });
  }

  const batches = JSON.parse(rawBody.toString("utf8"));
  // Implement this in your application using a durable idempotency key.
  await saveShamCashEvent(eventId, batches);
  return new Response(null, { status: 204 });
}
```

---

## 7. Account Linking & Subscription Lifecycle Endpoints

> [!NOTE]
> Per AlphaZero [`plans/payments/requirement.md`](../../plans/payments/requirement.md), account linking and subscription renewals are managed on the ShamCash API dashboard, while the app monitors account health (`status`, `subscription_expires_at`, `provider_session_status`). These endpoints are documented for completeness and operational/health tooling.
> All mutating endpoints in this section require **Account and subscription controls via API** enabled on the token (`403 API_MANAGEMENT_DISABLED` otherwise).

### 7.1 `POST /link-sessions` — Create a Linking Session
Creates a login QR for the ShamCash wallet owner to scan under *My account → Linked devices*.
- **Body (optional JSON):** `{"target_account_id": "acc_example"}` to re-link an expired `provider_session_status` while preserving `account_id` and subscription (must scan the same ShamCash wallet). Omit body for a new link.
- **Response (`201 LINK_SESSION_CREATED`, `Cache-Control: no-store`):**
```json
{
  "status": "success",
  "code": "LINK_SESSION_CREATED",
  "message": "تم إنشاء جلسة الربط. امسح رمز QR من تطبيق ShamCash.",
  "data": {
    "link_session_id": "lnk_example",
    "state": "pending",
    "qr_payload": {
      "sessionId": "...",
      "publicKey": "...",
      "infoDevice": { "deviceName": "K-ABC123", "os": "Android", "browser": "Mobile Chrome" }
    },
    "qr_text": "{\"sessionId\":\"...\",\"publicKey\":\"...\",\"infoDevice\":{\"deviceName\":\"K-ABC123\",\"os\":\"Android\",\"browser\":\"Mobile Chrome\"}}",
    "qr_image": "data:image/png;base64,...",
    "expires_at": "2026-10-20T16:10:00+03:00",
    "remaining_seconds": 600,
    "approval_received": false,
    "poll_after_seconds": 3
  }
}
```
- **Notes:** 600-second scan window. Linking does not activate a trial or charge the platform wallet.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`, `API_MANAGEMENT_DISABLED`, `ACCOUNT_NOT_FOUND`.

### 7.2 `GET /link-sessions/{link_session_id}` — Poll Linking Status
Poll with at most **1 in-flight request**, waiting `>= poll_after_seconds` (currently `3s`) between completed requests (use a generous ~120s HTTP timeout).
- `pending` → HTTP `200`, `LINK_PENDING` (`account_id: null`). If `approval_received: true`, the server reserves up to 180s to finalize profile verification — keep polling even if `remaining_seconds` reaches `0`.
- `success` → HTTP `200`, `LINK_SUCCESS` (`data.account_id` and `data.account`).
- `expired` → HTTP `410`, `LINK_EXPIRED`.
- `failed` → HTTP `400`, `LINK_FAILED`.
- `502 UPSTREAM_UNAVAILABLE` → transient transport error; retry with backoff.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`, `API_MANAGEMENT_DISABLED`, `NOT_FOUND`, `LINK_EXPIRED`, `LINK_FAILED`, `UPSTREAM_UNAVAILABLE`.

### 7.3 `GET /link-sessions/{link_session_id}/qr` — Download Linking QR as PNG
Returns raw `image/png` bytes (`Cache-Control: no-store`) for a pending, unapproved session.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`, `API_MANAGEMENT_DISABLED`, `NOT_FOUND`, `LINK_EXPIRED`, `LINK_QR_UNAVAILABLE` (`409`).

### 7.4 `DELETE /accounts/{account_id}` — Remove Account Link
Removes the platform link, credentials, and cache, and stops auto-renewal (does **not** delete the ShamCash wallet or refund unused subscription time).
- **Response (`200 ACCOUNT_REMOVED`):** `data: { "account_id": "acc_example" }`.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`, `API_MANAGEMENT_DISABLED`, `ACCOUNT_NOT_FOUND`.

### 7.5 `GET /plans` — List Available Subscription Plans
Returns `data.plans[]` containing `id`, `code`, `name`, `price_usd` (after owner's discount), `base_price_usd`, `discount_percent`, `compare_price_usd` (`null` or number), and `duration_days`.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`.

### 7.6 `POST /accounts/{account_id}/trial` — Activate Free Trial
No body, no wallet charge. Returns `200 TRIAL_STARTED` with `data.account`.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`, `API_MANAGEMENT_DISABLED`, `ACCOUNT_NOT_FOUND`, `TRIAL_ALREADY_USED` (`409`), `SUBSCRIPTION_ALREADY_ACTIVE` (`409`).

### 7.7 `POST /accounts/{account_id}/subscription` — Subscribe or Extend Prepaid Time
Charges `periods × price_usd` from the platform USD wallet. Preserves remaining trial/paid time.
- **Required Header:** `Idempotency-Key` (1–128 chars: letters, digits, `.`, `_`, `:`, `-`). Replaying same key+body returns original receipt; mismatched params return `409 IDEMPOTENCY_KEY_REUSED`.
- **Optional Body:** `{"plan_id": "plan_example", "periods": 3}` (`periods`: `1–120`, default `1`; omit `plan_id` for default plan).
- **Response (`200 SUBSCRIPTION_ACTIVATED`):** returns `account`, `subscription_id`, `account_id`, `plan_id`, `periods`, `duration_days`, `price_usd`, `base_price_usd`, `discount_percent`, `charged_usd`, `wallet_balance_usd`, `subscription_expires_at`, `remaining_seconds`, `auto_renew`.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`, `API_MANAGEMENT_DISABLED`, `ACCOUNT_NOT_FOUND`, `PLAN_NOT_FOUND`, `INSUFFICIENT_BALANCE`, `IDEMPOTENCY_KEY_REQUIRED`, `IDEMPOTENCY_KEY_REUSED`.

### 7.8 `PATCH /accounts/{account_id}/subscription` — Set Auto-Renew
- **Body:** `{"auto_renew": false}` (`boolean`, required).
- **Response (`200 AUTO_RENEW_UPDATED`):** `data: { "account_id", "auto_renew", "subscription_expires_at" }`.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`, `API_MANAGEMENT_DISABLED`, `ACCOUNT_NOT_FOUND`.

### 7.9 `POST /accounts/{account_id}/subscription/cancel` — Cancel Subscription
Ends current subscription and disables auto-renewal.
- **Response (`200 SUBSCRIPTION_CANCELLED`):** `data: { "account": { ... } }`.
- **Errors:** `AUTH_MISSING`, `AUTH_INVALID`, `VALIDATION_ERROR`, `INTERNAL_ERROR`, `API_MANAGEMENT_DISABLED`, `ACCOUNT_NOT_FOUND`, `SUBSCRIPTION_NOT_ACTIVE` (`409`).

---

## 8. Slice 3 Implementation Notes & Sandbox Verification Checklist

When implementing `Providers/ShamCash` in Slice 3 and running the secret-gated sandbox smoke required by [`plans/payments/sham_cash_payments_transaction_flows.md`](../../plans/payments/sham_cash_payments_transaction_flows.md), verify and account for these exact wire quirks:

1. **JSON Value Type Differences Across Endpoints:**
   - `GET /transactions` returns `transaction_id` as a JSON **integer** (`184627893`) and `amount` as a JSON **number** (`0.1`).
   - `GET /invoices/{id}`, `POST /invoices`, and both **webhook** routes return `transaction_id` as a JSON **string** (`"8312431"`) and `amount` as a JSON **string** (`"20000"`).
   - Use tolerant deserialization in the ShamCash wire DTOs (e.g., accept number-or-string for `transaction_id` and `amount`, normalizing `ExternalTransactionId` to its canonical string digits and `amount` to `decimal`).
2. **`GET /balances` Field Name (`balance` vs `available`):**
   - Web docs show `balances[].balance`, while the Python SDK (`shamcash/models.py`) parses `balances[].available`. Verify the live sandbox response and support reading `available ?? balance`.
3. **Invoice `completed` Does NOT Imply Exact Payment:**
   - ShamCash marks `partial` and `overpaid` invoices as `status: "completed", active: false`.
   - AlphaZero's normalizer must map every non-exact, currency-mismatched, after-window, or unmatched movement to the **Unapplied Funds** path (`UnappliedReceipt`), never `PurchasePaid`.
4. **Incoming vs. Outgoing Movement Discovery:**
   - `GET /transactions` returns **incoming** transfers only.
   - `POST <base_url>/transactions` webhook delivers both `incoming` and `outgoing` transfers within a rolling 2-day window.
   - Because ShamCash has no refund API, outgoing support reversals and settlements rely on confirmed outgoing `transaction_id` evidence (and/or webhook `/transactions` `direction: "outgoing"`).
5. **Rate Limit Budget (`6 req/min` per `account_id`):**
   - `GET /accounts/{id}`, `GET /balances`, and `GET /transactions` share the 6 req/min bucket.
   - Note that `GET /invoices/{id}` is a separate endpoint, though all reads should still handle `429 RATE_LIMIT_EXCEEDED` and respect `Retry-After`.
6. **Sandbox Smoke Verification Items:**
   - Confirm exact `X-ShamCash-Signature` header casing, `t=...,v1=...` signing string, and 300s timestamp tolerance.
   - Confirm `X-ShamCash-Event-ID` reuse on webhook retry when returning non-2xx.
   - Confirm `POST /invoices` `Idempotency-Key` replay (`200`) vs conflict (`409 IDEMPOTENCY_CONFLICT`), `PAYMENT_NOTE_IN_USE` (`409`), and `order_id` round-tripping in both `GET /invoices/{id}` and `POST <base_url>/invoice`.
   - Confirm `GET /balances` exact field name (`balance` vs `available`) and `GET /transactions` pagination / `UPSTREAM_UNAVAILABLE` behavior.

---

## 9. Official Resources
- **API Reference:** [https://shamcash-api.com/en/docs](https://shamcash-api.com/en/docs) (Arabic: `/ar/docs`)
- **Payment Integration Guide:** [https://shamcash-api.com/en/integration](https://shamcash-api.com/en/integration)
- **Official Python SDK (Reference for models/exceptions):** `pip install shamcash` — [GitHub: Melchersman/shamcash](https://github.com/Melchersman/shamcash) | [PyPI](https://pypi.org/project/shamcash/)
