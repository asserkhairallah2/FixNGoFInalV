using System.Net;
using System.Text;
using FixNGo.Application.DTOs;
using FixNGo.Application.Interfaces;
using FixNGo.Domain;
using FixNGo.Domain.Entities;
using FixNGo.Infrastructure.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FixNGo.Api.Tests;

[Collection("api")]
public sealed class StripeIntegrationTests(ApiTestHost host)
{
    private const string TestWebhookSecret = "whsec_unit_test_secret_key_for_hmac_verification";

    private sealed class FakeStripeCheckoutGateway : IStripeCheckoutGateway
    {
        private readonly IClock _clock;
        public FakeStripeCheckoutGateway(IClock clock) => _clock = clock;

        public bool IsConfigured => true;
        public string PublishableKey => "pk_test_fake_publishable_key";
        public string Currency => "egp";

        public Task<StripeGatewayIntentResult> CreatePaymentIntentAsync(
            Guid invoiceId, string invoiceNumber, Guid customerId, string? customerEmail, long amountMinor, CancellationToken ct = default) =>
            Task.FromResult(new StripeGatewayIntentResult(
                $"pi_fake_{invoiceId:N}"[..24],
                $"pi_fake_{invoiceId:N}_secret_test",
                "requires_payment_method",
                amountMinor,
                "egp"));

        public Task<StripeGatewaySessionResult> CreateCheckoutSessionAsync(
            Guid invoiceId, string invoiceNumber, Guid? requestId, Guid customerId, string? customerEmail, long amountMinor, string returnBaseUrl, CancellationToken ct = default) =>
            Task.FromResult(new StripeGatewaySessionResult(
                $"cs_test_{invoiceId:N}"[..24],
                $"https://checkout.stripe.com/c/pay/cs_test_{invoiceId:N}"));

        public Task<StripeGatewayVerificationResult> VerifyPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default) =>
            Task.FromResult(new StripeGatewayVerificationResult(true, "succeeded", paymentIntentId, null, 25000, null));

        public Task<StripeGatewayVerificationResult> VerifyCheckoutSessionAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult(new StripeGatewayVerificationResult(true, "paid", sessionId, null, 25000, null));

        public StripeGatewayVerificationResult ParseVerifiedWebhookEvent(string rawJson, string signatureHeader)
        {
            var inner = new StripeCheckoutGateway(
                new HttpClient(),
                new StripeOptions
                {
                    PublishableKey = PublishableKey,
                    SecretKey = "sk_test_fake",
                    WebhookSecret = TestWebhookSecret,
                    Currency = "egp"
                },
                _clock,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<StripeCheckoutGateway>.Instance);
            return inner.ParseVerifiedWebhookEvent(rawJson, signatureHeader);
        }
    }

    [Fact]
    public async Task Stripe_Intent_Confirm_And_Idempotent_Hmac_Webhook_Settle_Invoice_And_Credit_Wallet_Once()
    {
        Guid requestId = Guid.Empty;
        Guid invoiceId = Guid.Empty;
        string invoiceNumber = string.Empty;
        var mechanicId = host.Id(ApiTestHost.Mechanic);
        var ownerId = host.Id(ApiTestHost.Owner);
        int jobsBefore = 0;

        long walletBefore = await host.WithDb(db =>
        {
            var w = db.Wallets.FirstOrDefault(x => x.UserId == mechanicId);
            var sum = w is null ? 0L : db.WalletEntries.Where(e => e.WalletId == w.Id).Sum(e => e.AmountMinor);
            jobsBefore = db.ProviderProfiles.FirstOrDefault(p => p.UserId == mechanicId)?.CompletedJobs ?? 0;
            return Task.FromResult(sum);
        });

        await host.WithDb(async db =>
        {
            var st = db.ServiceTypes.First(s => s.Kind == RequestKind.Mechanic);
            var req = new ServiceRequest
            {
                Code = "MR-STRP-" + Random.Shared.Next(1000, 9999),
                CustomerId = ownerId,
                AssignedProviderId = mechanicId,
                ServiceTypeId = st.Id,
                Kind = RequestKind.Mechanic,
                PickupLatitude = 30.0444,
                PickupLongitude = 31.2357,
                PickupAddress = "Tahrir Square, Cairo",
                EstimateMinor = 33000,
                QuoteMinor = 33000,
                Status = RequestStatus.AwaitingPayment
            };
            db.ServiceRequests.Add(req);
            var inv = new Invoice
            {
                Number = "INV-STRP-" + Random.Shared.Next(10000, 99999),
                RequestId = req.Id,
                CustomerId = ownerId,
                SubtotalMinor = 30000,
                ServiceFeeMinor = 3000,
                TotalMinor = 33000,
                LinesJson = "[{\"label\":\"Service\",\"amountMinor\":30000}]",
                Status = InvoiceStatus.Unpaid
            };
            db.Invoices.Add(inv);
            await db.SaveChangesAsync();
            requestId = req.Id;
            invoiceId = inv.Id;
            invoiceNumber = inv.Number;
        });

        using var scope = host.Services.CreateScope();
        var dbCtx = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var fakeGateway = scope.ServiceProvider.GetRequiredService<IPaymentGateway>();
        var notifier = scope.ServiceProvider.GetRequiredService<INotifier>();
        var settings = scope.ServiceProvider.GetRequiredService<FixNGo.Application.Services.SettingsService>();
        var stripeSvc = new FixNGo.Application.Services.PaymentService(
            dbCtx, clock, fakeGateway, notifier, settings, new FakeStripeCheckoutGateway(clock));

        // 1. Create Stripe PaymentIntent
        var intent = await stripeSvc.CreateStripeIntentAsync(ownerId, invoiceId);
        intent.PublishableKey.Should().Be("pk_test_fake_publishable_key");
        intent.AmountMinor.Should().Be(33000);
        intent.Currency.Should().Be("egp");
        intent.ClientSecret.Should().Contain("_secret_");

        // 2. Tampered webhook signature must fail verification
        var webhookJson = $$"""
        {
          "id": "evt_test_stripe_1",
          "type": "payment_intent.succeeded",
          "data": {
            "object": {
              "id": "{{intent.PaymentIntentId}}",
              "status": "succeeded",
              "amount": 33000,
              "currency": "egp",
              "metadata": {
                "invoiceId": "{{invoiceId}}",
                "invoiceNumber": "{{invoiceNumber}}"
              }
            }
          }
        }
        """;

        var badAct = () => stripeSvc.HandleStripeWebhookAsync(webhookJson, "t=1700000000,v1=deadbeef");
        await badAct.Should().ThrowAsync<DomainException>();

        // 3. Valid HMAC-signed webhook settles invoice & credits mechanic wallet
        var validSig = StripeCheckoutGateway.ComputeWebhookSignatureHeader(webhookJson, TestWebhookSecret, clock.UtcNow);
        await stripeSvc.HandleStripeWebhookAsync(webhookJson, validSig);

        // 4. Replaying the exact same webhook AND calling ConfirmStripePaymentAsync must remain 100% idempotent
        await stripeSvc.HandleStripeWebhookAsync(webhookJson, validSig);
        var confirmed = await stripeSvc.ConfirmStripePaymentAsync(ownerId, invoiceId, new StripeConfirmRequest(PaymentIntentId: intent.PaymentIntentId));
        confirmed.Status.Should().Be(PaymentStatus.Succeeded);
        confirmed.Method.Should().Be(PaymentMethodType.Stripe);

        await host.WithDb(async db =>
        {
            var inv = db.Invoices.First(x => x.Id == invoiceId);
            inv.Status.Should().Be(InvoiceStatus.Paid);
            inv.Method.Should().Be(PaymentMethodType.Stripe);

            var req = db.ServiceRequests.First(x => x.Id == requestId);
            req.Status.Should().Be(RequestStatus.Completed, "Stripe payment must automatically close/complete the request without requiring a rating");
            req.CompletedAt.Should().NotBeNull();
            req.PaymentMethod.Should().Be(PaymentMethodType.Stripe);

            var prof = db.ProviderProfiles.FirstOrDefault(p => p.UserId == mechanicId);
            if (prof is not null)
                prof.CompletedJobs.Should().Be(jobsBefore + 1, "completed jobs must increment exactly once across webhook + confirm");

            db.Notifications.Any(n => n.UserId == mechanicId && n.Type == NotificationType.StatusCompleted && n.DeepLink == $"request:{requestId}?done=1")
                .Should().BeTrue("provider must receive real-time completion notification when customer pays via Stripe");

            var w = db.Wallets.First(x => x.UserId == mechanicId);
            var afterBalance = db.WalletEntries.Where(e => e.WalletId == w.Id).Sum(e => e.AmountMinor);
            (afterBalance - walletBefore).Should().Be(30000, "provider net subtotal must be credited exactly once");
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task Customer_Selecting_Cash_Then_Switching_To_Stripe_Supersedes_Cash_Completes_Request_And_Credits_Once()
    {
        Guid requestId = Guid.Empty;
        Guid invoiceId = Guid.Empty;
        var mechanicId = host.Id(ApiTestHost.Mechanic);
        var ownerId = host.Id(ApiTestHost.Owner);

        long walletBefore = await host.WithDb(db =>
        {
            var w = db.Wallets.FirstOrDefault(x => x.UserId == mechanicId);
            var sum = w is null ? 0L : db.WalletEntries.Where(e => e.WalletId == w.Id).Sum(e => e.AmountMinor);
            return Task.FromResult(sum);
        });

        await host.WithDb(async db =>
        {
            var st = db.ServiceTypes.First(s => s.Kind == RequestKind.Mechanic);
            var req = new ServiceRequest
            {
                Code = "MR-SWCH-" + Random.Shared.Next(1000, 9999),
                CustomerId = ownerId,
                AssignedProviderId = mechanicId,
                ServiceTypeId = st.Id,
                Kind = RequestKind.Mechanic,
                PickupLatitude = 30.0444,
                PickupLongitude = 31.2357,
                PickupAddress = "Zamalek, Cairo",
                EstimateMinor = 22000,
                QuoteMinor = 22000,
                Status = RequestStatus.Working
            };
            db.ServiceRequests.Add(req);
            var inv = new Invoice
            {
                Number = "INV-SWCH-" + Random.Shared.Next(10000, 99999),
                RequestId = req.Id,
                CustomerId = ownerId,
                SubtotalMinor = 20000,
                ServiceFeeMinor = 2000,
                TotalMinor = 22000,
                LinesJson = "[{\"label\":\"Service\",\"amountMinor\":20000}]",
                Status = InvoiceStatus.Unpaid
            };
            db.Invoices.Add(inv);
            await db.SaveChangesAsync();
            requestId = req.Id;
            invoiceId = inv.Id;
        });

        using var scope = host.Services.CreateScope();
        var dbCtx = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var clock = scope.ServiceProvider.GetRequiredService<IClock>();
        var fakeGateway = scope.ServiceProvider.GetRequiredService<IPaymentGateway>();
        var notifier = scope.ServiceProvider.GetRequiredService<INotifier>();
        var settings = scope.ServiceProvider.GetRequiredService<FixNGo.Application.Services.SettingsService>();
        var stripeSvc = new FixNGo.Application.Services.PaymentService(
            dbCtx, clock, fakeGateway, notifier, settings, new FakeStripeCheckoutGateway(clock));

        // 1. Customer initially selects Cash -> pending provider confirmation, request stays Working
        var cashPay = await stripeSvc.PayAsync(ownerId, invoiceId, new PayRequest(PaymentMethodType.Cash, IdempotencyKey: $"cash-sw-{invoiceId:N}"));
        cashPay.Status.Should().Be(PaymentStatus.Pending);

        // 2. Customer decides to pay online via Stripe instead before provider confirms cash
        var intent = await stripeSvc.CreateStripeIntentAsync(ownerId, invoiceId);
        var stripePay = await stripeSvc.ConfirmStripePaymentAsync(ownerId, invoiceId, new StripeConfirmRequest(PaymentIntentId: intent.PaymentIntentId));
        stripePay.Status.Should().Be(PaymentStatus.Succeeded);
        stripePay.Method.Should().Be(PaymentMethodType.Stripe);

        await host.WithDb(async db =>
        {
            var inv = db.Invoices.First(x => x.Id == invoiceId);
            inv.Status.Should().Be(InvoiceStatus.Paid);
            inv.Method.Should().Be(PaymentMethodType.Stripe);
            inv.CustomerCashConfirmed.Should().BeFalse();

            var req = db.ServiceRequests.First(x => x.Id == requestId);
            req.Status.Should().Be(RequestStatus.Completed);
            req.CustomerCashConfirmed.Should().BeFalse();

            var cashPayments = db.Payments.Where(p => p.RequestId == requestId && p.Method == PaymentMethodType.Cash).ToList();
            cashPayments.Should().OnlyContain(p => p.Status == PaymentStatus.Failed);

            var w = db.Wallets.First(x => x.UserId == mechanicId);
            var afterBalance = db.WalletEntries.Where(e => e.WalletId == w.Id).Sum(e => e.AmountMinor);
            (afterBalance - walletBefore).Should().Be(20000);
            await Task.CompletedTask;
        });
    }

    [Fact]
    public async Task SiteGateMiddleware_Allows_Stripe_Webhook_Path_Without_Gate_Cookie_And_Enforces_Hmac()
    {
        const string openSslApr1 = "$apr1$testsalt$.Zk.brPWPkBvHwW74p3WA1";
        var tmpHtpasswd = Path.Combine(Path.GetTempPath(), $"fixngo-stripe-gate-{Guid.NewGuid():N}.htpasswd");
        File.WriteAllText(tmpHtpasswd, $"gateuser:{openSslApr1}\n");

        try
        {
            await using var baseFactory = new WebApplicationFactory<Program>();
            await using var gatedFactory = baseFactory.WithWebHostBuilder(b =>
            {
                b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["SiteGate:HtpasswdPath"] = tmpHtpasswd,
                    ["Stripe:PublishableKey"] = "pk_test_gate",
                    ["Stripe:SecretKey"] = "sk_test_gate",
                    ["Stripe:WebhookSecret"] = TestWebhookSecret
                }));
                b.ConfigureServices(services =>
                {
                    services.RemoveAll<IStripeCheckoutGateway>();
                    services.AddScoped<IStripeCheckoutGateway>(sp =>
                        new FakeStripeCheckoutGateway(sp.GetRequiredService<IClock>()));
                });
            });

            using var client = gatedFactory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = false
            });

            // Normal API endpoint without cookie returns 403 site.gate_required
            using var blockedRes = await client.GetAsync("/api/v1/system/status");
            blockedRes.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // Stripe webhook endpoint bypasses browser gate cookie and reaches HMAC check:
            // Signed valid ping event returns 200 OK
            var payload = """{"id":"evt_ping","type":"ping","data":{"object":{}}}""";
            var sig = StripeCheckoutGateway.ComputeWebhookSignatureHeader(payload, TestWebhookSecret, DateTime.UtcNow);
            using var whReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/payments/stripe/webhook")
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            whReq.Headers.Add("Stripe-Signature", sig);
            using var whRes = await client.SendAsync(whReq);
            whRes.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            if (File.Exists(tmpHtpasswd)) File.Delete(tmpHtpasswd);
        }
    }

    [Fact]
    public async Task Legacy_PaidInvoice_Stuck_In_AwaitingPayment_SelfHeals_To_Completed_On_Startup_And_ReadThrough()
    {
        var mechanicId = host.Id(ApiTestHost.Mechanic);
        var ownerId = host.Id(ApiTestHost.Owner);
        Guid startupReqId = Guid.Empty;
        Guid readReqId = Guid.Empty;

        await host.WithDb(async db =>
        {
            var st = db.ServiceTypes.First(s => s.Kind == RequestKind.Mechanic);
            var paidAt = DateTime.UtcNow.AddDays(-2);

            var r1 = new ServiceRequest
            {
                Code = "MR-HEAL1-" + Random.Shared.Next(1000, 9999),
                CustomerId = ownerId,
                AssignedProviderId = mechanicId,
                ServiceTypeId = st.Id,
                Kind = RequestKind.Mechanic,
                PickupLatitude = 30.0381,
                PickupLongitude = 31.0124,
                PickupAddress = "26th of July Corridor, Sheikh Zayed",
                EstimateMinor = 20000,
                QuoteMinor = 20000,
                PaymentMethod = PaymentMethodType.Stripe,
                Status = RequestStatus.AwaitingPayment
            };
            var i1 = new Invoice
            {
                Number = "INV-HEAL1-" + Random.Shared.Next(10000, 99999),
                RequestId = r1.Id,
                CustomerId = ownerId,
                SubtotalMinor = 15000,
                ServiceFeeMinor = 5000,
                TotalMinor = 20000,
                LinesJson = "[{\"label\":\"Service\",\"amountMinor\":15000}]",
                Method = PaymentMethodType.Stripe,
                Status = InvoiceStatus.Paid,
                IssuedAt = paidAt
            };

            var r2 = new ServiceRequest
            {
                Code = "MR-HEAL2-" + Random.Shared.Next(1000, 9999),
                CustomerId = ownerId,
                AssignedProviderId = mechanicId,
                ServiceTypeId = st.Id,
                Kind = RequestKind.Mechanic,
                PickupLatitude = 30.0444,
                PickupLongitude = 31.2357,
                PickupAddress = "Downtown Cairo",
                EstimateMinor = 25000,
                QuoteMinor = 25000,
                PaymentMethod = PaymentMethodType.Stripe,
                Status = RequestStatus.AwaitingPayment
            };
            db.ServiceRequests.AddRange(r1, r2);
            db.Invoices.Add(i1);
            await db.SaveChangesAsync();
            startupReqId = r1.Id;
            readReqId = r2.Id;

            var healed = await FixNGo.Infrastructure.DatabaseSetup.ReconcilePaidRequestsAsync((FixNGo.Infrastructure.AppDbContext)db);
            healed.Should().BeGreaterOrEqualTo(1);
            var reloaded1 = db.ServiceRequests.First(x => x.Id == startupReqId);
            reloaded1.Status.Should().Be(RequestStatus.Completed);
            reloaded1.CompletedAt.Should().NotBeNull();

            // Now mark r2's invoice Paid after startup to verify runtime read-through self-healing on GET /api/v1/requests
            db.Invoices.Add(new Invoice
            {
                Number = "INV-HEAL2-" + Random.Shared.Next(10000, 99999),
                RequestId = r2.Id,
                CustomerId = ownerId,
                SubtotalMinor = 20000,
                ServiceFeeMinor = 5000,
                TotalMinor = 25000,
                LinesJson = "[{\"label\":\"Service\",\"amountMinor\":20000}]",
                Method = PaymentMethodType.Stripe,
                Status = InvoiceStatus.Paid,
                IssuedAt = paidAt
            });
            await db.SaveChangesAsync();
        });

        using var ownerClient = host.Client(ApiTestHost.Owner);
        var (codeList, listJson) = await Http.Get(ownerClient, "/api/v1/requests");
        codeList.Should().Be(HttpStatusCode.OK);
        var r2Json = listJson.EnumerateArray().First(x => x.GuidOf("id") == readReqId);
        r2Json.Text("status").Should().Be("Completed");
        r2Json.Text("invoiceStatus").Should().Be("Paid");
    }
}
