# AlphaZero Learning Academy

A multi-tenant learning platform: academies host courses, and students buy access either with Access Codes (offline economy) or supported online payment providers. This glossary is the shared language across the platform's modules.

## Language

### Platform & Tenancy

**Platform**:
AlphaZero itself — the SaaS operator that hosts academies. The seller of record for every online purchase and the recipient of the commission share.
_Avoid_: the SaaS, the system

**Academy**:
One academy hosted on the platform. The codebase models this as a Tenant. An Academy starts Active, may move back and forth between Active and Suspended, and ends permanently when Deactivated; removing an Academy deactivates it and reserves its Subdomain permanently.
_Avoid_: organization, workspace, school

**Subdomain**:
The unique, lowercase hostname label that identifies an Academy on the Platform. Once assigned to an Academy, it stays permanently reserved even after the Academy is Deactivated.
_Avoid_: slug, tenant id, domain when referring to the label alone

**Reserved Subdomain**:
A Subdomain held by the Platform that no Academy may claim, even when no Academy occupies it.
_Avoid_: blocked slug, blacklist entry

**Suspended Academy**:
An Academy temporarily paused by the Platform. It remains discoverable so learners see its status, and can be reactivated back to Active.
_Avoid_: deleted academy, disabled account

**Deactivated Academy**:
An Academy permanently ended and removed from public lookup. Deactivation is terminal — a Deactivated Academy cannot be reactivated or suspended, and its Subdomain cannot be reused.
_Avoid_: archived academy, hard-deleted tenant

**Student**:
A learner who pays for and consumes access to academy resources.
_Avoid_: user, customer, buyer

**Library**:
A physical retail branch that sells access codes over the counter.
_Avoid_: store, branch

### Identity & Access

**Global User**:
A cross-tenant human identity owned by Keycloak (primarily Students and families), not bound to any single Academy.
_Avoid_: local user, admin principal

**Tenant User**:
An API-managed record mapping one Global User into a specific Academy, created via token exchange. Receives access through assigned managed Role principals (such as course enrollment plans).
_Avoid_: IAM Principal, staff account

**IAM Principal**:
An Academy- or Platform-scoped security identity modeled after AWS IAM. A `User` principal with a non-null `PrincipalScope` authenticates with username/password (used for admins, content creators, support, and library staff); a `Role` principal with a null `PrincipalScope` is a managed template that cannot log in directly and is assigned to Tenant Users.
_Avoid_: Global User, Tenant User

**Principal Scope**:
The ARN boundary pattern assigned to a login-able IAM Principal (`PrincipalType.User`). It caps every permission check made by that principal regardless of attached policies.
_Avoid_: role name, tenant header

### Access & Selling

**Access Code**:
A single-use code that grants one student access to one course plan when redeemed.
_Avoid_: voucher, coupon, key, license

**Redemption**:
The act of a student activating an access code on their own account.

**Sale**:
The offline record of an access code sold at a Library; the money never touches the platform.
_Avoid_: purchase, payment

**Purchase**:
A confirmed online acquisition by a Student, funded by one exact provider movement and granting access through Courses' source-aware access capability.
_Avoid_: sale, checkout attempt, payment

**Purchase Activation**:
The event that asks Courses to grant access for a completed Purchase through its shared, source-aware access capability.

**Course Plan**:
A purchasable tier of a course: it names the tier and defines the access window (no window means indefinite access).

**Course Asset**:
A course-scoped reference to an underlying media or content resource (such as a Video, Document, or Assessment), allowing the same resource to be reused across multiple courses in an Academy without re-uploading.
_Avoid_: attachment, media copy

**Placement**:
The position of a curriculum resource inside a specific course, independent of the underlying asset's own identity. Learners address content by placement rather than by underlying asset identity.
_Avoid_: flat asset id, direct link

**Public Preview**:
Anonymous, enrollment-free access to a single curriculum resource explicitly marked as previewable inside a published course, independent of storage visibility.
_Avoid_: public bucket, free tier

**Assignment Expiry**:
The frozen point in time after which a Tenant User's assigned managed Role principal ceases to grant access, computed from the granting source's access window at grant time (no expiry means indefinite access).
_Avoid_: principal expiry, enrollment clock

**Contextual Authorization**:
An authorization check in which a caller requests access to an underlying resource through a container it belongs to (such as a Course), verified against both the caller's permission on the container and active membership of the resource inside that container.
_Avoid_: client-trusted scope, delegated bypass

**Price Catalog**:
The payments-module-owned record of what each sellable costs.
_Avoid_: price book, product table, pricing table

**Product**:
A Payments-owned mirror of one source item and its availability; in the MVP, one Course Plan. Courses changes reach it through versioned events. Whether it is Sellable is derived in Payments.
_Avoid_: course, catalog row

**Price**:
An immutable amount and currency offered for one Product. Changing a Price archives it and creates another.
_Avoid_: Course Plan, provider price

**Checkout Session**:
A Student's pending or completed provider attempt, locking one Product, Price, and Provider Currency Route. Only confirmed money produces a Purchase.
_Avoid_: purchase, order, cart

**Sellable**:
A source-available Product with an active compatible Price, offered only while its Academy and at least one Provider Currency Route are enabled.
_Avoid_: SKU, offering

**Eligibility**:
The business decision whether a Student may start checkout for a Product. Active course access rejects a new attempt; financial history alone does not.
_Avoid_: database uniqueness, payment status

### Money

**Ledger**:
The append-only, double-entry record of every monetary event on the platform; balances are derived from it and entries are never edited or deleted.
_Avoid_: transactions table, wallet

**Balance Owed**:
An Academy's accrued, not-yet-settled share of Purchases for one Provider Account and currency, derived from the Ledger.

**Settlement**:
A confirmed transfer reducing one Academy's payable for one Provider Account and currency. The source may be a Platform bank account or a provider wallet, depending on policy.
_Avoid_: provider payout, withdrawal

**Provider Payout**:
A confirmed money movement from a Provider Account's clearing balance to a Platform bank account; it relocates Platform-held funds rather than settling an Academy payable.
_Avoid_: Settlement, withdrawal

**Provider Asset**:
The Ledger account tracking Platform-owned funds held inside one Provider Account and currency (such as a Stripe clearing balance or ShamCash Wallet).
_Avoid_: Academy payable, Platform bank account

**Commission Share**:
The Platform's percentage of each Purchase, configurable per Academy; the remainder is the Academy's share. Processing fees are borne by the Platform's share.

**Provider**:
A payment integration identified by an immutable machine name such as `stripe` or `sham-cash`. Enabling a database row does not install adapter code.
_Avoid_: provider account, gateway when identity matters

**Provider Account**:
One Platform-owned external account for one Provider and environment. It partitions movements, routes, Ledger accounts, reconciliation, and health.
_Avoid_: Academy account, Ledger account

**Provider Currency Route**:
An enabled integration/settlement currency and presentment mode for one Provider Account. It determines method eligibility, not price.
_Avoid_: Price, Academy route

**Payment Method**:
A Student-facing checkout choice, such as card or exact transfer, derived from an eligible Provider Currency Route.
_Avoid_: Provider Currency Route, Provider Account

**Provider Transaction**:
The immutable normalized record of an external money movement, unique within its Provider Account.
_Avoid_: webhook event, Ledger entry

**Presentment Currency**:
The currency the Student was charged. It may differ from Stripe's settlement currency under Adaptive Pricing.
_Avoid_: reporting currency

**Adaptive Pricing**:
A Stripe Checkout capability that presents and collects payment in a Student's local Presentment Currency while settling the locked integration amount in the route's Settlement Currency.
_Avoid_: dynamic currency conversion, multi-currency pricing

**Settlement Currency**:
The currency of one Provider Account's Ledger and analytics partition.
_Avoid_: global base currency

**Reporting Currency**:
The Settlement Currency of one Provider Account analytics partition. MVP has no normalized cross-provider/cross-currency reporting total.
_Avoid_: global base currency

**Capture**:
The confirmed incoming provider movement that creates a Purchase, allocates its split in the Ledger, and requests access.
_Avoid_: checkout completion page, Sale

**Reversal**:
An append-only Ledger effect that returns or withdraws some/all of a Purchase through a Refund or lost Dispute.
_Avoid_: rollback, edited capture

**Refund Request**:
A Student's request for money back, reviewed by Platform finance. Approval chooses an amount and creates a Refund; the request itself moves no money.
_Avoid_: refund, dispute

**Refund**:
A partial or full reversal of a Purchase. A Pending Refund reserves refundable amount; a Succeeded Refund confirms provider movement; a Failed Refund releases that reservation. Revocation is explicit per Refund, except a fully refunded Purchase always loses access.
_Avoid_: refund request, dispute

**Remaining Refundable**:
Purchase settlement gross minus Pending/Succeeded Refunds and Dispute Exposure currently withdrawn and not reinstated.
_Avoid_: settleable balance, unrefunded amount

**Dispute**:
A formal provider chargeback against a Purchase. Opening is paperwork and does not imply cash moved; cash is booked when withdrawn or reinstated, while closing records Won or Lost. Only providers with dispute capability create one.

**Dispute Fee**:
A non-refundable or conditionally returned provider chargeback fee assessed when dispute funds are withdrawn, booked to Provider Fees at withdrawal time.
_Avoid_: refund fee, penalty

**Dispute Exposure**:
The disputed amount currently withdrawn and not reinstated. It reduces Remaining Refundable independently from whether the Dispute paperwork is still Open or has closed Lost.
_Avoid_: open dispute amount

**Short Hold**:
The initial settlement hold window after a Purchase capture during which newly accrued Academy Payable funds are withheld from Settleable Balance (for example, 14 days at 100% on Stripe routes).
_Avoid_: payout delay, grace period

**Rolling Reserve**:
A percentage of accrued Academy Payable withheld through the route's dispute hold window to cover potential refunds and chargebacks (for example, 10% through day 120 on Stripe routes).
_Avoid_: escrow, frozen funds

**Settleable Balance**:
The amount that may be transferred from one exact Academy payable after Pending Refunds, open Refund Requests, risk reserves, and reconciliation requirements are applied.
_Avoid_: available balance, Balance Owed

**Unapplied Funds**:
A provider-scoped liability for incoming money that cannot yet become a Purchase, such as a partial, excess, duplicate, late, or unmatched receipt.
_Avoid_: failed payment

**Payment Review Case**:
An evidence-backed maker/checker workflow for applying or returning Unapplied Funds, exceptional provider-support reversals, adjustments, or Settlements.
_Avoid_: status override, support ticket
