using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlphaZero.Modules.Payments.Application.Providers;
using AlphaZero.Modules.Payments.Application.Webhooks;
using AlphaZero.Modules.Payments.Domain.Finance;
using AlphaZero.Modules.Payments.Domain.Providers;
using AlphaZero.Modules.Payments.Infrastructure.Providers.ShamCash;
using AlphaZero.Shared.Domain;
using ErrorOr;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Payments.UnitTests.Infrastructure.ShamCash;

public sealed class ShamCashEventNormalizerTests
{
    private const string WebhookSecret = "whsec_unit_test";
    private const string ApiSecret = "api_token_unit_test";
    private const string NoteHmacSecret = "note_hmac_unit_test";

    [Fact]
    public async Task VerifyAsync_rejects_missing_event_id_stale_or_bad_signature_as_unauthorized()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var normalizer = CreateNormalizer(now, new StubSessionLookup([DefaultAccount()]), (_, _) => throw new InvalidOperationException());
        var body = Encoding.UTF8.GetBytes("""[{"account_id":"acc_1","invoices":[]}]""");

        var missingEventId = await normalizer.VerifyAsync(
            new Dictionary<string, string> { ["X-ShamCash-Signature"] = Sign(now, body, WebhookSecret) },
            body, "invoice", CancellationToken.None);
        missingEventId.IsError.Should().BeTrue();
        missingEventId.FirstError.Type.Should().Be(ErrorType.Unauthorized);

        var staleSig = await normalizer.VerifyAsync(
            new Dictionary<string, string>
            {
                ["X-ShamCash-Event-ID"] = "evt-1",
                ["X-ShamCash-Signature"] = Sign(now.AddSeconds(-305), body, WebhookSecret)
            },
            body, "invoice", CancellationToken.None);
        staleSig.IsError.Should().BeTrue();
        staleSig.FirstError.Type.Should().Be(ErrorType.Unauthorized);

        var badSig = await normalizer.VerifyAsync(
            new Dictionary<string, string>
            {
                ["X-ShamCash-Event-ID"] = "evt-1",
                ["X-ShamCash-Signature"] = Sign(now, body, "wrong-secret")
            },
            body, "invoice", CancellationToken.None);
        badSig.IsError.Should().BeTrue();
        badSig.FirstError.Type.Should().Be(ErrorType.Unauthorized);
    }

    [Fact]
    public async Task VerifyAsync_bypasses_secret_cache_once_on_rotated_webhook_secret_and_sets_batch_envelope()
    {
        var now = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
        var account = DefaultAccount();
        var secrets = new RotatingSecretResolver(new()
        {
            [account.WebhookSecretName] = "old-webhook-secret",
            [account.CredentialSecretName] = ApiSecret,
            ["note-hmac"] = NoteHmacSecret
        }, new()
        {
            [account.WebhookSecretName] = WebhookSecret
        });

        var normalizer = CreateNormalizer(now, new StubSessionLookup([account]), (_, _) => throw new InvalidOperationException(), secrets);
        var body = Encoding.UTF8.GetBytes("""[{"account_id":"acc_1","invoices":[]}]""");

        var result = await normalizer.VerifyAsync(
            new Dictionary<string, string>
            {
                ["x-shamcash-event-id"] = "evt-rotated-1",
                ["x-shamcash-signature"] = Sign(now, body, WebhookSecret)
            },
            body, "invoice", CancellationToken.None);

        result.IsError.Should().BeFalse();
        result.Value.IsBatch.Should().BeTrue();
        result.Value.ExternalObjectId.Should().BeNull();
        result.Value.ProviderAccountId.Should().Be(account.ProviderAccountId);
        result.Value.ProviderAccountIds.Should().Equal(account.ProviderAccountId);
        result.Value.EventType.Should().Be("invoice");
    }

    [Fact]
    public async Task Transactions_callback_correlates_payment_note_in_window_and_enriches_from_get_invoice()
    {
        var now = new DateTime(2026, 11, 30, 12, 35, 0, DateTimeKind.Utc);
        var account = DefaultAccount();
        var sessionId = Guid.Parse("22222222-3333-4444-5555-666666666666");
        var createdAt = now.AddMinutes(-35);
        var expiresAt = createdAt.AddMinutes(30); // expired 5 mins ago, but payment occurred at createdAt + 10m!
        var paidAt = createdAt.AddMinutes(10);
        var note = ShamCashPaymentNoteGenerator.Generate(NoteHmacSecret, sessionId);

        var session = new ShamCashSessionCandidate(
            sessionId, account.ProviderAccountId, "inv_late_1", "Expired",
            createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, null);
        var lookup = new StubSessionLookup([account], [session]);

        var normalizer = CreateNormalizer(now, lookup, (req, _) =>
        {
            req.Method.Should().Be(HttpMethod.Get);
            req.RequestUri!.AbsolutePath.Should().EndWith("/invoices/inv_late_1");
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    invoice_id = "inv_late_1",
                    status = "completed",
                    active = false,
                    created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                    expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                    amount = "50000",
                    currency = "SYP",
                    payment_result = "exact",
                    account_id = "acc_1",
                    order_id = sessionId.ToString("D"),
                    payment = new
                    {
                        transaction_id = "8312431",
                        amount = "50000",
                        currency = "SYP",
                        occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                    }
                }
            })));
        });

        var payloadJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = "acc_1",
                transactions = new[]
                {
                    new
                    {
                        transaction_id = 8312431,
                        direction = "incoming",
                        amount = 50000m,
                        currency = "SYP",
                        payment_note = note,
                        peer_address = "a123",
                        occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                    }
                }
            }
        });

        var stored = new StoredProviderWebhook(
            Guid.NewGuid(), "sham-cash", account.ProviderAccountId, "evt-tx-1", "transactions",
            null, ProviderEnvironment.Test, false, 1, now, null, null, payloadJson);

        var actions = await normalizer.NormalizeAsync(stored, CancellationToken.None);

        actions.IsError.Should().BeFalse();
        var capture = actions.Value.Should().ContainSingle()
            .Which.Should().BeOfType<NormalizedWebhookAction.ExactCapture>().Subject;
        capture.CheckoutSessionId.Should().Be(sessionId);
        capture.ExternalTransactionId.Should().Be("8312431");
        capture.ExternalPaymentId.Should().Be("inv_late_1");
        capture.SettlementGross.Should().Be(50000m);
        capture.SettlementCurrency.Should().Be("SYP");
        capture.VerifiedLatePayment.Should().BeTrue();
    }

    [Fact]
    public async Task Transactions_callback_replays_post_invoices_when_external_checkout_id_is_null()
    {
        var now = new DateTime(2026, 11, 30, 12, 10, 0, DateTimeKind.Utc);
        var account = DefaultAccount();
        var sessionId = Guid.Parse("33333333-4444-5555-6666-777777777777");
        var createdAt = now.AddMinutes(-10);
        var expiresAt = createdAt.AddMinutes(30);
        var paidAt = now.AddMinutes(-2);
        var note = ShamCashPaymentNoteGenerator.Generate(NoteHmacSecret, sessionId);

        var session = new ShamCashSessionCandidate(
            sessionId, account.ProviderAccountId, null, "Pending",
            createdAt, 25.50m, "USD", "USD", PresentmentMode.Exact, null);
        var lookup = new StubSessionLookup([account], [session]);

        string? capturedIdempotencyKey = null;
        var normalizer = CreateNormalizer(now, lookup, (req, _) =>
        {
            req.Method.Should().Be(HttpMethod.Post);
            req.RequestUri!.AbsolutePath.Should().EndWith("/invoices");
            capturedIdempotencyKey = req.Headers.GetValues("Idempotency-Key").Single();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    invoice_id = "inv_replayed_1",
                    status = "completed",
                    active = false,
                    created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                    expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                    amount = "25.5",
                    currency = "USD",
                    payment_result = "exact",
                    account_id = "acc_1",
                    order_id = sessionId.ToString("D"),
                    payment = new
                    {
                        transaction_id = "99001122",
                        amount = "25.5",
                        currency = "USD",
                        occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                    }
                }
            })));
        });

        var payloadJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = "acc_1",
                transactions = new[]
                {
                    new
                    {
                        transaction_id = "99001122",
                        direction = "incoming",
                        amount = "25.50",
                        currency = "USD",
                        payment_note = note,
                        peer_address = "a123",
                        occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                    }
                }
            }
        });

        var stored = new StoredProviderWebhook(
            Guid.NewGuid(), "sham-cash", account.ProviderAccountId, "evt-tx-replay", "transactions",
            null, ProviderEnvironment.Test, false, 1, now, null, null, payloadJson);

        var actions = await normalizer.NormalizeAsync(stored, CancellationToken.None);

        actions.IsError.Should().BeFalse();
        capturedIdempotencyKey.Should().Be(sessionId.ToString("D"));
        var capture = actions.Value.Should().ContainSingle()
            .Which.Should().BeOfType<NormalizedWebhookAction.ExactCapture>().Subject;
        capture.ExternalPaymentId.Should().Be("inv_replayed_1");
        capture.SettlementGross.Should().Be(25.50m);
        capture.SettlementCurrency.Should().Be("USD");
    }

    [Fact]
    public async Task Invoice_callback_maps_partial_overpaid_after_window_and_outgoing_correctly()
    {
        var now = new DateTime(2026, 11, 30, 12, 40, 0, DateTimeKind.Utc);
        var account = DefaultAccount();
        var sessionPartial = Guid.NewGuid();
        var sessionLate = Guid.NewGuid();
        var createdAt = now.AddMinutes(-40);
        var expiresAt = createdAt.AddMinutes(30);

        var lookup = new StubSessionLookup([account], [
            new ShamCashSessionCandidate(sessionPartial, account.ProviderAccountId, "inv_partial", "Pending",
                createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, null),
            new ShamCashSessionCandidate(sessionLate, account.ProviderAccountId, "inv_late", "Pending",
                createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, null)
        ]);

        var normalizer = CreateNormalizer(now, lookup, (_, _) => throw new InvalidOperationException());

        var invoicePayload = JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = "acc_1",
                invoices = new object[]
                {
                    new
                    {
                        invoice_id = "inv_partial",
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                        amount = "50000",
                        currency = "SYP",
                        payment_result = "partial",
                        order_id = sessionPartial.ToString("D"),
                        payment = new
                        {
                            transaction_id = "1001",
                            amount = "20000",
                            currency = "SYP",
                            occurred_at = new DateTimeOffset(createdAt.AddMinutes(5), TimeSpan.Zero)
                        }
                    },
                    new
                    {
                        invoice_id = "inv_late",
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                        amount = "50000",
                        currency = "SYP",
                        payment_result = "exact", // even if provider tagged exact, occurred_at >= expires_at!
                        order_id = sessionLate.ToString("D"),
                        payment = new
                        {
                            transaction_id = "1002",
                            amount = "50000",
                            currency = "SYP",
                            occurred_at = new DateTimeOffset(expiresAt, TimeSpan.Zero)
                        }
                    }
                }
            }
        });

        var storedInvoices = new StoredProviderWebhook(
            Guid.NewGuid(), "sham-cash", account.ProviderAccountId, "evt-inv-nonexact", "invoice",
            null, ProviderEnvironment.Test, false, 1, now, null, null, invoicePayload);

        var invoiceActions = await normalizer.NormalizeAsync(storedInvoices, CancellationToken.None);
        invoiceActions.IsError.Should().BeFalse();
        invoiceActions.Value.Should().HaveCount(2);

        var partial = invoiceActions.Value[0].Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        partial.Reason.Should().Be("PartialPayment");
        partial.Amount.Should().Be(20000m);
        partial.ExpireLinkedSession.Should().BeTrue();
        partial.CheckoutSessionId.Should().Be(sessionPartial);
        partial.TransactionType.Should().Be(ProviderTransactionType.Capture);

        var afterWindow = invoiceActions.Value[1].Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        afterWindow.Reason.Should().Be("AfterWindowPayment");
        afterWindow.ExpireLinkedSession.Should().BeTrue();
        afterWindow.CheckoutSessionId.Should().Be(sessionLate);
    }

    [Fact]
    public async Task Invoice_and_transactions_callbacks_map_overpaid_received_duplicate_currency_mismatch_unmatched_and_outgoing()
    {
        var now = new DateTime(2026, 11, 30, 12, 45, 0, DateTimeKind.Utc);
        var account = DefaultAccount();
        var createdAt = now.AddMinutes(-15);
        var expiresAt = createdAt.AddMinutes(30);

        var sessionOverpaid = Guid.NewGuid();
        var sessionReceivedOpen = Guid.NewGuid();
        var sessionCompleted = Guid.NewGuid();
        var sessionMismatch = Guid.NewGuid();
        var sessionDupNoteTx = Guid.NewGuid();
        var dupNote = ShamCashPaymentNoteGenerator.Generate(NoteHmacSecret, sessionDupNoteTx);

        var lookup = new StubSessionLookup([account], [
            new ShamCashSessionCandidate(sessionOverpaid, account.ProviderAccountId, "inv_overpaid", "Pending",
                createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, null),
            new ShamCashSessionCandidate(sessionReceivedOpen, account.ProviderAccountId, "inv_received_open", "Pending",
                createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, null),
            new ShamCashSessionCandidate(sessionCompleted, account.ProviderAccountId, "inv_completed", "Completed",
                createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, "2001"),
            new ShamCashSessionCandidate(sessionMismatch, account.ProviderAccountId, "inv_mismatch", "Pending",
                createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, null),
            new ShamCashSessionCandidate(sessionDupNoteTx, account.ProviderAccountId, "inv_dup_note", "Expired",
                createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, null)
        ]);

        var normalizer = CreateNormalizer(now, lookup, (req, _) =>
        {
            req.RequestUri!.AbsolutePath.Should().EndWith("/invoices/inv_dup_note");
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    invoice_id = "inv_dup_note",
                    status = "completed",
                    active = false,
                    created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                    expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                    amount = "50000",
                    currency = "SYP",
                    payment_result = "exact",
                    account_id = "acc_1",
                    order_id = sessionDupNoteTx.ToString("D"),
                    payment = new
                    {
                        transaction_id = "3001",
                        amount = "50000",
                        currency = "SYP",
                        occurred_at = new DateTimeOffset(createdAt.AddMinutes(5), TimeSpan.Zero)
                    }
                }
            })));
        });

        var invoicePayload = JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = "acc_1",
                invoices = new object[]
                {
                    new
                    {
                        invoice_id = "inv_overpaid",
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                        amount = "50000",
                        currency = "SYP",
                        payment_result = "overpaid",
                        order_id = sessionOverpaid.ToString("D"),
                        payment = new
                        {
                            transaction_id = "2002",
                            amount = "65000",
                            currency = "SYP",
                            occurred_at = new DateTimeOffset(createdAt.AddMinutes(5), TimeSpan.Zero)
                        }
                    },
                    new
                    {
                        invoice_id = "inv_received_open",
                        status = "pending",
                        active = true,
                        created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                        amount = "50000",
                        currency = "SYP",
                        payment_result = "received",
                        order_id = sessionReceivedOpen.ToString("D"),
                        payment = new
                        {
                            transaction_id = "2003",
                            amount = "50000",
                            currency = "SYP",
                            occurred_at = new DateTimeOffset(createdAt.AddMinutes(6), TimeSpan.Zero)
                        }
                    },
                    new
                    {
                        invoice_id = "inv_completed",
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                        amount = "50000",
                        currency = "SYP",
                        payment_result = "exact",
                        order_id = sessionCompleted.ToString("D"),
                        payment = new
                        {
                            transaction_id = "2004",
                            amount = "50000",
                            currency = "SYP",
                            occurred_at = new DateTimeOffset(createdAt.AddMinutes(7), TimeSpan.Zero)
                        }
                    },
                    new
                    {
                        invoice_id = "inv_mismatch",
                        status = "completed",
                        active = false,
                        created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                        expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                        amount = "50000",
                        currency = "SYP",
                        payment_result = "exact",
                        order_id = sessionMismatch.ToString("D"),
                        payment = new
                        {
                            transaction_id = "2005",
                            amount = "50000",
                            currency = "USD",
                            occurred_at = new DateTimeOffset(createdAt.AddMinutes(8), TimeSpan.Zero)
                        }
                    }
                }
            }
        });

        var invStored = new StoredProviderWebhook(
            Guid.NewGuid(), "sham-cash", account.ProviderAccountId, "evt-inv-more", "invoice",
            null, ProviderEnvironment.Test, false, 1, now, null, null, invoicePayload);

        var invActions = await normalizer.NormalizeAsync(invStored, CancellationToken.None);
        invActions.IsError.Should().BeFalse();
        invActions.Value.Should().HaveCount(4);

        var overpaid = invActions.Value[0].Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        overpaid.Reason.Should().Be("Overpayment");
        overpaid.Amount.Should().Be(65000m);
        overpaid.ExpireLinkedSession.Should().BeTrue();

        var receivedOpen = invActions.Value[1].Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        receivedOpen.Reason.Should().Be("ReceivedPayment");
        receivedOpen.ExpireLinkedSession.Should().BeFalse("ShamCash invoice is still active=true");

        var duplicateNote = invActions.Value[2].Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        duplicateNote.Reason.Should().Be("DuplicateSessionReceipt");
        duplicateNote.ExpireLinkedSession.Should().BeFalse();

        var mismatch = invActions.Value[3].Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        mismatch.Reason.Should().Be("CurrencyMismatch");
        mismatch.ExpireLinkedSession.Should().BeTrue();

        var txPayload = JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = "acc_1",
                transactions = new object[]
                {
                    new
                    {
                        transaction_id = "3002",
                        direction = "incoming",
                        amount = "50000",
                        currency = "SYP",
                        payment_note = dupNote,
                        peer_address = "p1",
                        occurred_at = new DateTimeOffset(createdAt.AddMinutes(9), TimeSpan.Zero)
                    },
                    new
                    {
                        transaction_id = "3003",
                        direction = "incoming",
                        amount = "15000",
                        currency = "SYP",
                        payment_note = (string?)null,
                        peer_address = "p2",
                        occurred_at = new DateTimeOffset(createdAt.AddMinutes(10), TimeSpan.Zero)
                    },
                    new
                    {
                        transaction_id = "3004",
                        direction = "outgoing",
                        amount = "20000",
                        currency = "SYP",
                        payment_note = (string?)null,
                        peer_address = "p3",
                        occurred_at = new DateTimeOffset(createdAt.AddMinutes(11), TimeSpan.Zero)
                    }
                }
            }
        });

        var txStored = new StoredProviderWebhook(
            Guid.NewGuid(), "sham-cash", account.ProviderAccountId, "evt-tx-more", "transactions",
            null, ProviderEnvironment.Test, false, 1, now, null, null, txPayload);

        var txActions = await normalizer.NormalizeAsync(txStored, CancellationToken.None);
        txActions.IsError.Should().BeFalse();
        txActions.Value.Should().HaveCount(3);

        var dupTx = txActions.Value[0].Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        dupTx.Reason.Should().Be("DuplicateSessionReceipt");
        dupTx.ExternalTransactionId.Should().Be("3002");

        var unmatchedTx = txActions.Value[1].Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        unmatchedTx.Reason.Should().Be("UnmatchedTransfer");
        unmatchedTx.TransactionType.Should().Be(ProviderTransactionType.Transfer);
        unmatchedTx.CheckoutSessionId.Should().BeNull();

        var outgoingTx = txActions.Value[2].Should().BeOfType<NormalizedWebhookAction.OutgoingTransfer>().Subject;
        outgoingTx.ExternalTransactionId.Should().Be("3004");
        outgoingTx.Amount.Should().Be(20000m);
        outgoingTx.Currency.Should().Be("SYP");
    }

    [Fact]
    public async Task Transactions_callback_matches_payment_note_in_48h_fallback_window_and_emits_after_window_payment()
    {
        var now = new DateTime(2026, 11, 30, 14, 0, 0, DateTimeKind.Utc);
        var account = DefaultAccount();
        var sessionId = Guid.Parse("44444444-5555-6666-7777-888888888888");
        var createdAt = now.AddHours(-2);
        var expiresAt = createdAt.AddMinutes(30);
        var paidAt = now; // 2 hours after session creation, outside the 65-minute primary window
        var note = ShamCashPaymentNoteGenerator.Generate(NoteHmacSecret, sessionId);

        var session = new ShamCashSessionCandidate(
            sessionId, account.ProviderAccountId, "inv_fallback_late", "Expired",
            createdAt, 50000m, "SYP", "SYP", PresentmentMode.Exact, null);
        var lookup = new StubSessionLookup([account], [session]);

        var normalizer = CreateNormalizer(now, lookup, (req, _) =>
        {
            req.Method.Should().Be(HttpMethod.Get);
            req.RequestUri!.AbsolutePath.Should().EndWith("/invoices/inv_fallback_late");
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                status = "success",
                code = "SUCCESS",
                message = "ok",
                data = new
                {
                    invoice_id = "inv_fallback_late",
                    status = "expired",
                    active = false,
                    created_at = new DateTimeOffset(createdAt, TimeSpan.Zero),
                    expires_at = new DateTimeOffset(expiresAt, TimeSpan.Zero),
                    amount = "50000",
                    currency = "SYP",
                    account_id = "acc_1",
                    order_id = sessionId.ToString("D")
                }
            })));
        });

        var payloadJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                account_id = "acc_1",
                transactions = new[]
                {
                    new
                    {
                        transaction_id = "88990011",
                        direction = "incoming",
                        amount = 50000m,
                        currency = "SYP",
                        payment_note = note,
                        peer_address = "a999",
                        occurred_at = new DateTimeOffset(paidAt, TimeSpan.Zero)
                    }
                }
            }
        });

        var stored = new StoredProviderWebhook(
            Guid.NewGuid(), "sham-cash", account.ProviderAccountId, "evt-tx-fallback", "transactions",
            null, ProviderEnvironment.Test, false, 1, now, null, null, payloadJson);

        var actions = await normalizer.NormalizeAsync(stored, CancellationToken.None);

        actions.IsError.Should().BeFalse();
        var unapplied = actions.Value.Should().ContainSingle()
            .Which.Should().BeOfType<NormalizedWebhookAction.UnappliedReceipt>().Subject;
        unapplied.Reason.Should().Be("AfterWindowPayment");
        unapplied.CheckoutSessionId.Should().Be(sessionId);
        unapplied.ExternalPaymentId.Should().Be("inv_fallback_late");
        unapplied.ExternalTransactionId.Should().Be("88990011");
    }

    private static ShamCashAccountSnapshot DefaultAccount() =>
        new(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            "acc_1",
            ProviderEnvironment.Test,
            "cred-secret",
            "webhook-secret");

    private static ShamCashEventNormalizer CreateNormalizer(
        DateTime now,
        IShamCashSessionLookup lookup,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> httpResponder,
        IPaymentSecretResolver? secretResolver = null)
    {
        var clock = new FixedClock(now);
        var options = new ShamCashOptions
        {
            BaseUrl = "https://shamcash.unit.test/v1/",
            NoteHmacSecretName = "note-hmac"
        };
        var secrets = secretResolver ?? new RotatingSecretResolver(new()
        {
            ["webhook-secret"] = WebhookSecret,
            ["cred-secret"] = ApiSecret,
            ["note-hmac"] = NoteHmacSecret
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IClock>(clock);
        services.AddSingleton(secrets);
        services.AddSingleton(options);
        services.AddSingleton<ShamCashRateLimitCoordinator>();
        services.AddShamCashResilientHttpClient(options)
            .ConfigurePrimaryHttpMessageHandler(() => new StubHttpHandler(httpResponder));
        services.AddScoped<ShamCashApiClient>();
        var sp = services.BuildServiceProvider();

        return new ShamCashEventNormalizer(
            lookup,
            sp.GetRequiredService<ShamCashApiClient>(),
            secrets,
            options,
            clock,
            NullLogger<ShamCashEventNormalizer>.Instance);
    }

    private static string Sign(DateTime timestampUtc, byte[] rawBody, string secret)
    {
        var unix = new DateTimeOffset(timestampUtc, TimeSpan.Zero).ToUnixTimeSeconds();
        var prefix = Encoding.UTF8.GetBytes($"{unix}.");
        var payload = new byte[prefix.Length + rawBody.Length];
        Buffer.BlockCopy(prefix, 0, payload, 0, prefix.Length);
        Buffer.BlockCopy(rawBody, 0, payload, prefix.Length, rawBody.Length);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload);
        return $"t={unix},v1={Convert.ToHexString(hash).ToLowerInvariant()}";
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime Now => now;
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class RotatingSecretResolver(
        Dictionary<string, string> initial,
        Dictionary<string, string>? rotated = null) : IPaymentSecretResolver
    {
        public Task<ErrorOr<string>> ResolveAsync(string secretName, bool bypassCache = false, CancellationToken cancellationToken = default)
        {
            if (bypassCache && rotated is not null && rotated.TryGetValue(secretName, out var fresh))
                return Task.FromResult<ErrorOr<string>>(fresh);

            return initial.TryGetValue(secretName, out var value)
                ? Task.FromResult<ErrorOr<string>>(value)
                : Task.FromResult<ErrorOr<string>>(Error.Conflict("Payments.SecretUnavailable", $"Missing {secretName}"));
        }
    }

    private sealed class StubSessionLookup(
        IReadOnlyList<ShamCashAccountSnapshot> accounts,
        IReadOnlyList<ShamCashSessionCandidate>? sessions = null) : IShamCashSessionLookup
    {
        private readonly IReadOnlyList<ShamCashSessionCandidate> _sessions = sessions ?? [];

        public Task<IReadOnlyList<ShamCashAccountSnapshot>> GetShamCashAccountsAsync(CancellationToken cancellationToken) =>
            Task.FromResult(accounts);

        public Task<ShamCashSessionCandidate?> FindSessionByOrderOrExternalIdAsync(
            Guid providerAccountId,
            Guid? orderSessionId,
            string? externalCheckoutId,
            CancellationToken cancellationToken) =>
            Task.FromResult(_sessions.FirstOrDefault(s =>
                s.ProviderAccountId == providerAccountId
                && ((orderSessionId.HasValue && s.SessionId == orderSessionId.Value)
                    || (!string.IsNullOrWhiteSpace(externalCheckoutId) && s.ExternalCheckoutId == externalCheckoutId))));

        public Task<IReadOnlyList<ShamCashSessionCandidate>> FindCandidateSessionsInWindowAsync(
            Guid providerAccountId,
            DateTime windowStartUtc,
            DateTime windowEndUtc,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ShamCashSessionCandidate>>(
                _sessions.Where(s =>
                    s.ProviderAccountId == providerAccountId
                    && s.CreatedAtUtc >= windowStartUtc
                    && s.CreatedAtUtc <= windowEndUtc).ToArray());

        public Task<IReadOnlyList<ShamCashSessionCandidate>> FindStalePendingSessionsAsync(
            Guid providerAccountId,
            DateTime createdBeforeUtc,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ShamCashSessionCandidate>>(
                _sessions.Where(s =>
                    s.ProviderAccountId == providerAccountId
                    && s.Status == "Pending"
                    && s.ExternalCheckoutId != null
                    && s.CreatedAtUtc <= createdBeforeUtc)
                .Take(limit)
                .ToArray());
    }
}
