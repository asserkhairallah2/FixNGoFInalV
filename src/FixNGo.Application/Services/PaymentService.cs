using System.Text.Json;
using FixNGo.Application.DTOs;
using FixNGo.Application.Interfaces;
using FixNGo.Domain;
using FixNGo.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace FixNGo.Application.Services;

/// <summary>Cards, charges, invoices, append-only wallet ledger, bank accounts and withdrawals.</summary>
public sealed class PaymentService(
    IAppDbContext db,
    IClock clock,
    IPaymentGateway gateway,
    INotifier notifier,
    SettingsService settings,
    IStripeCheckoutGateway? stripe = null) : IPaymentService
{
    // ---- Payment methods ----
    public async Task<IReadOnlyList<PaymentMethodDto>> MethodsAsync(Guid userId, CancellationToken ct = default) =>
        await db.PaymentMethods.Where(p => p.UserId == userId).OrderByDescending(p => p.IsDefault)
            .Select(p => Mappings.PaymentMethod(p)).ToListAsync(ct);

    public async Task<PaymentMethodDto> AddCardAsync(Guid userId, AddCardRequest req, CancellationToken ct = default)
    {
        var digits = new string(req.Number.Where(char.IsDigit).ToArray());
        if (!Rules.Luhn(digits)) throw new DomainException("payment.card_invalid", "Invalid card number.");
        if (req.ExpMonth < 1 || req.ExpMonth > 12 || req.ExpYear < DateTime.UtcNow.Year)
            throw new DomainException("payment.expiry_invalid", "Invalid expiry date.");
        var last4 = digits[^4..];
        if (await db.PaymentMethods.AnyAsync(p => p.UserId == userId && p.Type == PaymentMethodType.Card
                && p.Last4 == last4 && p.ExpMonth == req.ExpMonth && p.ExpYear == req.ExpYear, ct))
            throw new DomainException("payment.card_exists", "This card is already saved.");
        var pm = new PaymentMethod
        {
            UserId = userId, Type = PaymentMethodType.Card, Brand = BrandOf(digits), Last4 = digits[^4..],
            ExpMonth = req.ExpMonth, ExpYear = req.ExpYear, Token = digits, Label = req.Label,
            IsDefault = req.IsDefault || !await db.PaymentMethods.AnyAsync(p => p.UserId == userId, ct)
        };
        db.PaymentMethods.Add(pm);
        await db.SaveChangesAsync(ct);
        return Mappings.PaymentMethod(pm);
    }

    public async Task<PaymentMethodDto> AddApplePayAsync(Guid userId, string? label, CancellationToken ct = default)
    {
        var pm = new PaymentMethod
        {
            UserId = userId, Type = PaymentMethodType.ApplePay, Label = label, Last4 = "APPLE",
            IsDefault = !await db.PaymentMethods.AnyAsync(p => p.UserId == userId, ct)
        };
        db.PaymentMethods.Add(pm);
        await db.SaveChangesAsync(ct);
        return Mappings.PaymentMethod(pm);
    }

    public async Task RemoveMethodAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        var pm = await db.PaymentMethods.FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct)
            ?? throw new DomainException("payment.method_not_found", "Payment method not found.");
        db.PaymentMethods.Remove(pm);
        if (pm.IsDefault)
        {
            var next = await db.PaymentMethods.FirstOrDefaultAsync(p => p.UserId == userId, ct);
            if (next is not null) next.IsDefault = true;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<PaymentMethodDto> SetDefaultAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        var pm = await db.PaymentMethods.FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, ct)
            ?? throw new DomainException("payment.method_not_found", "Payment method not found.");
        foreach (var other in db.PaymentMethods.Where(p => p.UserId == userId && p.IsDefault && p.Id != id)) other.IsDefault = false;
        pm.IsDefault = true;
        await db.SaveChangesAsync(ct);
        return Mappings.PaymentMethod(pm);
    }

    // ---- Invoices & charges ----
    public async Task<InvoiceDto> InvoiceForRequestAsync(Guid callerId, bool isAdmin, Guid requestId, CancellationToken ct = default)
    {
        var invDto = await EnsureInvoiceAsync(requestId, ct);
        if (!isAdmin && invDto.Id != Guid.Empty)
        {
            var r = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == requestId, ct);
            if (r is not null && r.CustomerId != callerId && r.AssignedProviderId != callerId)
                throw new DomainException("auth.forbidden", "You cannot view this invoice.");
        }
        return invDto;
    }

    public async Task<IReadOnlyList<InvoiceDto>> InvoicesAsync(Guid userId, CancellationToken ct = default) =>
        await db.Invoices.Where(i => i.CustomerId == userId).OrderByDescending(i => i.IssuedAt)
            .Select(i => Mappings.Invoice(i)).ToListAsync(ct);

    /// <summary>Issue (idempotently) an invoice for a completed request using its approved quote or estimate.</summary>
    public async Task<InvoiceDto> EnsureInvoiceAsync(Guid requestId, CancellationToken ct = default)
    {
        var r = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == requestId, ct)
            ?? throw new DomainException("request.not_found", "Request not found.");
        var latestQuote = await db.Quotes
            .Where(q => q.RequestId == requestId && q.Status != QuoteStatus.Rejected)
            .OrderByDescending(q => q.Status == QuoteStatus.Approved)
            .ThenByDescending(q => q.Version)
            .FirstOrDefaultAsync(ct);

        var (s, _) = await settings.CurrentAsync(ct);
        long subtotal;
        long fee;
        long total;
        string linesJson;

        if (latestQuote is not null)
        {
            subtotal = latestQuote.ProviderNetMinor;
            fee = latestQuote.ServiceFeeMinor;
            total = latestQuote.TotalMinor;
            var lines = new List<object>();
            if (latestQuote.CalloutMinor > 0) lines.Add(new { label = "Callout & Inspection", amountMinor = latestQuote.CalloutMinor });
            if (latestQuote.LaborMinor > 0) lines.Add(new { label = "Repair Labor", amountMinor = latestQuote.LaborMinor });
            if (latestQuote.PartsMinor > 0) lines.Add(new { label = "Spare Parts", amountMinor = latestQuote.PartsMinor });
            if (lines.Count == 0) lines.Add(new { label = "Service", amountMinor = subtotal });
            linesJson = JsonSerializer.Serialize(lines);
        }
        else
        {
            total = r.QuoteMinor ?? r.EstimateMinor ?? 0;
            var fullFeeThreshold = s.MechanicBaseMinor + s.ServiceFeeMinor;
            fee = total <= 0 ? 0 : total >= fullFeeThreshold ? s.ServiceFeeMinor : (long)Math.Round(total / 1.10 * 0.10);
            subtotal = Math.Max(0, total - fee);
            linesJson = JsonSerializer.Serialize(new[] { new { label = "Service", amountMinor = subtotal } });
        }

        var existing = await db.Invoices.FirstOrDefaultAsync(i => i.RequestId == requestId, ct);
        if (existing is not null)
        {
            if (existing.Status != InvoiceStatus.Paid &&
                (existing.TotalMinor != total || existing.SubtotalMinor != subtotal || existing.ServiceFeeMinor != fee))
            {
                existing.SubtotalMinor = subtotal;
                existing.ServiceFeeMinor = fee;
                existing.TotalMinor = total;
                existing.LinesJson = linesJson;
                await db.SaveChangesAsync(ct);
            }
            return Mappings.Invoice(existing);
        }

        var inv = new Invoice
        {
            Number = await Codes.NextAsync(db, "INV", ct), RequestId = requestId, CustomerId = r.CustomerId,
            SubtotalMinor = subtotal, ServiceFeeMinor = fee, TotalMinor = total,
            LinesJson = linesJson
        };
        db.Invoices.Add(inv);
        await db.SaveChangesAsync(ct);
        return Mappings.Invoice(inv);
    }

    /// <summary>Charge an invoice. Idempotent by key; card failures are returned as Failed payments (never thrown away).</summary>
    public async Task<PaymentDto> PayAsync(Guid userId, Guid invoiceId, PayRequest req, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(req.IdempotencyKey))
        {
            var dup = await db.Payments.FirstOrDefaultAsync(p => p.IdempotencyKey == req.IdempotencyKey, ct);
            if (dup is not null) return Mappings.Payment(dup);
        }
        var inv = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new DomainException("payment.invoice_not_found", "Invoice not found.");
        if (inv.CustomerId != userId) throw new DomainException("auth.forbidden", "This invoice is not yours.");
        if (inv.Status == InvoiceStatus.Paid) throw new DomainException("payment.already_paid", "Invoice is already paid.");

        if (req.Method == PaymentMethodType.Cash)
        {
            var cashPayment = await SelectCustomerCashAsync(inv, req.IdempotencyKey, ct);
            return Mappings.Payment(cashPayment);
        }

        string token;
        string? reference = null;
        if (req.Method == PaymentMethodType.Card)
        {
            var pm = req.PaymentMethodId is not null
                ? await db.PaymentMethods.FirstOrDefaultAsync(p => p.Id == req.PaymentMethodId && p.UserId == userId, ct)
                : await db.PaymentMethods.FirstOrDefaultAsync(p => p.UserId == userId && p.IsDefault && p.Type == PaymentMethodType.Card, ct);
            token = req.CardToken ?? pm?.Token ?? throw new DomainException("payment.method_required", "A card is required.");
            reference = pm?.Id.ToString();
        }
        else if (req.Method == PaymentMethodType.ApplePay) token = "applepay";
        else token = "card";

        var payment = new Payment
        {
            RequestId = inv.RequestId, BookingId = inv.BookingId, PayerId = userId, Method = req.Method,
            MethodReference = reference, AmountMinor = inv.TotalMinor, Status = PaymentStatus.Pending,
            IdempotencyKey = req.IdempotencyKey
        };
        db.Payments.Add(payment);

        var (success, txn, reason) = await gateway.ChargeAsync(token, inv.TotalMinor,
            req.IdempotencyKey ?? payment.Id.ToString(), ct);
        payment.GatewayTransactionId = txn;
        if (success)
        {
            payment.Status = PaymentStatus.Succeeded;
            payment.SettledAt = clock.UtcNow;
            inv.Status = InvoiceStatus.Paid;
            inv.Method = req.Method;
            inv.CustomerCashConfirmed = false;
            await SupersedePendingCashAsync(inv, $"Superseded by {req.Method} payment", ct);
            if (inv.RequestId is not null)
            {
                var reqRef = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == inv.RequestId, ct);
                if (reqRef is not null)
                {
                    reqRef.PaymentMethod = req.Method;
                    reqRef.CustomerCashConfirmed = false;
                }
            }
            await CreditProviderAsync(inv, payment, ct);
            var completedReq = await CompleteRequestUponSettlementAsync(inv, $"payment.{req.Method.ToString().ToLowerInvariant()}.settled", userId, ct);
            await db.SaveChangesAsync(ct);

            var customerDeepLink = inv.RequestId is not null ? $"C15?id={inv.RequestId}" : $"invoice:{inv.Id}";
            var providerDeepLink = inv.RequestId is not null ? $"request:{inv.RequestId}?done=1" : null;
            await notifier.NotifyUserAsync(userId, NotificationType.PaymentVerified, "Payment successful",
                completedReq?.Status == RequestStatus.Completed
                    ? $"Invoice {inv.Number} was paid and request {completedReq.Code} is completed."
                    : $"Invoice {inv.Number} was paid.",
                customerDeepLink, ct);
            await NotifyInvoiceCounterpartAsync(inv,
                completedReq?.Status == RequestStatus.Completed ? NotificationType.StatusCompleted : NotificationType.PaymentVerified,
                completedReq?.Status == RequestStatus.Completed ? "Payment received — Job completed" : "Payment received",
                completedReq?.Status == RequestStatus.Completed
                    ? $"Invoice {inv.Number} ({inv.SubtotalMinor / 100m:0.00} EGP net) was paid and job {completedReq.Code} is completed."
                    : $"Invoice {inv.Number} ({inv.TotalMinor / 100m:0.00} EGP) was settled.",
                ct, providerDeepLink);
            await BroadcastInvoicePartiesAsync(inv, "paid", ct);
            return Mappings.Payment(payment);
        }
        else
        {
            payment.Status = PaymentStatus.Failed;
            payment.FailureReason = reason;
            await db.SaveChangesAsync(ct);
            await notifier.NotifyUserAsync(userId, NotificationType.PaymentFailed, "Payment failed",
                reason ?? "The payment was declined.", $"invoice:{inv.Id}", ct);
            return Mappings.Payment(payment);
        }
    }

    private async Task CreditProviderAsync(Invoice inv, Payment? payment, CancellationToken ct)
    {
        var r = inv.RequestId is null ? null : await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == inv.RequestId, ct);
        if (r?.AssignedProviderId is null) return;
        var wallet = await db.Wallets.FirstOrDefaultAsync(w => w.UserId == r.AssignedProviderId, ct);
        if (wallet is null)
        {
            wallet = new Wallet { UserId = r.AssignedProviderId.Value };
            db.Wallets.Add(wallet);
            await db.SaveChangesAsync(ct);
        }
        if (await db.WalletEntries.AnyAsync(e => e.WalletId == wallet.Id && e.Type == WalletEntryType.JobEarning && e.Reference == inv.Number, ct))
            return;
        var (s, _) = await settings.CurrentAsync(ct);
        var gross = payment?.AmountMinor ?? inv.TotalMinor;
        var net = inv.SubtotalMinor > 0 ? inv.SubtotalMinor : Math.Max(0, gross - (gross >= s.ServiceFeeMinor ? s.ServiceFeeMinor : 0));
        db.WalletEntries.Add(new WalletEntry
        {
            WalletId = wallet.Id, Type = WalletEntryType.JobEarning, AmountMinor = net,
            Reference = inv.Number, At = clock.UtcNow
        });
    }

    public async Task<InvoiceDto> ConfirmCashAsync(Guid customerId, Guid invoiceId, CancellationToken ct = default)
    {
        var inv = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new DomainException("payment.invoice_not_found", "Invoice not found.");
        if (inv.CustomerId != customerId) throw new DomainException("auth.forbidden", "This invoice is not yours.");
        if (inv.Status == InvoiceStatus.Paid) return Mappings.Invoice(inv);
        await SelectCustomerCashAsync(inv, null, ct);
        return Mappings.Invoice(inv);
    }

    public async Task<InvoiceDto> ConfirmCashReceivedForRequestAsync(Guid providerId, Guid requestId, ConfirmCashReceivedRequest? req = null, CancellationToken ct = default)
    {
        var r = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == requestId, ct)
            ?? throw new DomainException("request.not_found", "Request not found.");
        if (r.AssignedProviderId != providerId)
            throw new DomainException("auth.forbidden", "This request is not assigned to you.");
        var ensured = await EnsureInvoiceAsync(requestId, ct);
        return await ConfirmCashReceivedAsync(providerId, ensured.Id, req, ct);
    }

    public async Task<InvoiceDto> ConfirmCashReceivedAsync(Guid providerId, Guid invoiceId, ConfirmCashReceivedRequest? req = null, CancellationToken ct = default)
    {
        var inv = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new DomainException("payment.invoice_not_found", "Invoice not found.");

        ServiceRequest? reqEntity = null;
        if (inv.RequestId is Guid reqId)
        {
            reqEntity = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == reqId, ct)
                ?? throw new DomainException("request.not_found", "Request not found.");
            if (reqEntity.AssignedProviderId != providerId)
                throw new DomainException("auth.forbidden", "This request is not assigned to you.");
        }
        else if (inv.BookingId is Guid bId)
        {
            var booking = await db.Bookings.FirstOrDefaultAsync(x => x.Id == bId, ct)
                ?? throw new DomainException("booking.not_found", "Booking not found.");
            var center = await db.ServiceCenters.FirstOrDefaultAsync(x => x.Id == booking.CenterId, ct);
            if (center is null || center.OwnerId != providerId)
                throw new DomainException("auth.forbidden", "This booking does not belong to your center.");
        }
        else
        {
            throw new DomainException("auth.forbidden", "You cannot confirm cash receipt for this invoice.");
        }

        if (inv.Status == InvoiceStatus.Paid)
        {
            await CompleteRequestUponSettlementAsync(inv, "payment.cash.provider_confirmed", providerId, ct);
            await db.SaveChangesAsync(ct);
            await BroadcastInvoicePartiesAsync(inv, "cash_settled", ct);
            return Mappings.Invoice(inv);
        }

        var payment = await db.Payments
            .Where(p => p.Method == PaymentMethodType.Cash
                        && ((inv.RequestId != null && p.RequestId == inv.RequestId) || (inv.BookingId != null && p.BookingId == inv.BookingId)))
            .OrderByDescending(p => p.Status == PaymentStatus.Pending)
            .ThenByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (payment is null)
        {
            payment = new Payment
            {
                RequestId = inv.RequestId,
                BookingId = inv.BookingId,
                PayerId = inv.CustomerId,
                Method = PaymentMethodType.Cash,
                AmountMinor = inv.TotalMinor,
                Status = PaymentStatus.Succeeded,
                SettledAt = clock.UtcNow
            };
            db.Payments.Add(payment);
        }
        else
        {
            payment.Method = PaymentMethodType.Cash;
            payment.AmountMinor = inv.TotalMinor;
            payment.Status = PaymentStatus.Succeeded;
            payment.SettledAt ??= clock.UtcNow;
        }

        inv.Method = PaymentMethodType.Cash;
        inv.Status = InvoiceStatus.Paid;
        inv.CustomerCashConfirmed = true;

        if (reqEntity is not null)
        {
            reqEntity.PaymentMethod = PaymentMethodType.Cash;
            reqEntity.CustomerCashConfirmed = true;
        }

        var collectedMinor = req?.CollectedMinor is > 0 ? req.CollectedMinor.Value : inv.TotalMinor;
        var review = inv.RequestId is not null
            ? await db.PaymentReviews.FirstOrDefaultAsync(pr => pr.RequestId == inv.RequestId.Value && pr.Status == PaymentReviewStatus.Pending, ct)
            : await db.PaymentReviews.FirstOrDefaultAsync(pr => pr.PaymentId == payment.Id && pr.Status == PaymentReviewStatus.Pending, ct);
        if (review is null)
        {
            db.PaymentReviews.Add(new PaymentReview
            {
                PaymentId = payment.Id,
                RequestId = inv.RequestId ?? Guid.Empty,
                RecordedMinor = inv.TotalMinor,
                CustomerConfirmedMinor = inv.TotalMinor,
                ProviderCollectedMinor = collectedMinor,
                Status = collectedMinor == inv.TotalMinor ? PaymentReviewStatus.Resolved : PaymentReviewStatus.Pending,
                Note = req?.Note
            });
        }
        else
        {
            review.PaymentId = payment.Id;
            review.RecordedMinor = inv.TotalMinor;
            if (review.CustomerConfirmedMinor <= 0) review.CustomerConfirmedMinor = inv.TotalMinor;
            review.ProviderCollectedMinor = collectedMinor;
            review.Status = collectedMinor == inv.TotalMinor ? PaymentReviewStatus.Resolved : PaymentReviewStatus.Pending;
            if (!string.IsNullOrWhiteSpace(req?.Note)) review.Note = req!.Note;
        }

        await CreditProviderAsync(inv, payment, ct);
        var completedReq = await CompleteRequestUponSettlementAsync(inv, "payment.cash.provider_confirmed", providerId, ct);
        await db.SaveChangesAsync(ct);

        var customerDeepLink = inv.RequestId is not null ? $"C15?id={inv.RequestId}" : $"invoice:{inv.Id}";
        var providerDeepLink = inv.RequestId is not null ? $"request:{inv.RequestId}?done=1" : $"invoice:{inv.Id}";
        var codeLabel = completedReq?.Code ?? reqEntity?.Code ?? inv.Number;

        await notifier.NotifyUserAsync(inv.CustomerId, NotificationType.StatusCompleted, "Cash received — Request completed",
            $"Your provider confirmed receiving {inv.TotalMinor / 100m:0.00} EGP in cash for {codeLabel}. Your request is now complete.",
            customerDeepLink, ct);
        await notifier.NotifyUserAsync(providerId, NotificationType.PaymentVerified, "Cash receipt confirmed",
            $"Cash payment for {inv.Number} ({inv.SubtotalMinor / 100m:0.00} EGP net) was recorded and job {codeLabel} is completed.",
            providerDeepLink, ct);
        await BroadcastInvoicePartiesAsync(inv, "cash_settled", ct);

        return Mappings.Invoice(inv);
    }

    private async Task<Payment> SelectCustomerCashAsync(Invoice inv, string? idempotencyKey, CancellationToken ct)
    {
        var wasAlreadySelected = inv.CustomerCashConfirmed && inv.Method == PaymentMethodType.Cash;
        inv.Method = PaymentMethodType.Cash;
        inv.CustomerCashConfirmed = true;

        var payment = await db.Payments
            .Where(p => p.PayerId == inv.CustomerId
                        && p.Method == PaymentMethodType.Cash
                        && p.Status == PaymentStatus.Pending
                        && ((inv.RequestId != null && p.RequestId == inv.RequestId) || (inv.BookingId != null && p.BookingId == inv.BookingId)))
            .OrderByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (payment is null)
        {
            payment = new Payment
            {
                RequestId = inv.RequestId,
                BookingId = inv.BookingId,
                PayerId = inv.CustomerId,
                Method = PaymentMethodType.Cash,
                AmountMinor = inv.TotalMinor,
                Status = PaymentStatus.Pending,
                IdempotencyKey = idempotencyKey
            };
            db.Payments.Add(payment);
        }
        else
        {
            payment.AmountMinor = inv.TotalMinor;
            if (string.IsNullOrWhiteSpace(payment.IdempotencyKey) && !string.IsNullOrWhiteSpace(idempotencyKey))
                payment.IdempotencyKey = idempotencyKey;
        }

        var review = inv.RequestId is not null
            ? await db.PaymentReviews.FirstOrDefaultAsync(pr => pr.RequestId == inv.RequestId.Value && pr.Status == PaymentReviewStatus.Pending, ct)
            : await db.PaymentReviews.FirstOrDefaultAsync(pr => pr.PaymentId == payment.Id && pr.Status == PaymentReviewStatus.Pending, ct);
        if (review is null)
        {
            db.PaymentReviews.Add(new PaymentReview
            {
                PaymentId = payment.Id,
                RequestId = inv.RequestId ?? Guid.Empty,
                RecordedMinor = inv.TotalMinor,
                CustomerConfirmedMinor = inv.TotalMinor,
                ProviderCollectedMinor = 0,
                Status = PaymentReviewStatus.Pending
            });
        }
        else
        {
            review.PaymentId = payment.Id;
            review.RecordedMinor = inv.TotalMinor;
            review.CustomerConfirmedMinor = inv.TotalMinor;
        }

        ServiceRequest? reqEntity = null;
        if (inv.RequestId is not null)
        {
            reqEntity = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == inv.RequestId, ct);
            if (reqEntity is not null)
            {
                reqEntity.PaymentMethod = PaymentMethodType.Cash;
                reqEntity.CustomerCashConfirmed = true;
                if (!wasAlreadySelected)
                {
                    db.RequestEvents.Add(new RequestEvent
                    {
                        RequestId = reqEntity.Id,
                        Status = reqEntity.Status,
                        Note = "payment.cash.selected",
                        ActorId = inv.CustomerId,
                        At = clock.UtcNow
                    });
                }
            }
        }

        await db.SaveChangesAsync(ct);

        if (!wasAlreadySelected)
        {
            var codeLabel = reqEntity?.Code ?? inv.Number;
            var customerDeepLink = inv.RequestId is not null ? $"C15?id={inv.RequestId}" : $"invoice:{inv.Id}";
            var providerDeepLink = inv.RequestId is not null ? $"request:{inv.RequestId}?collect=1" : $"invoice:{inv.Id}";

            await notifier.NotifyUserAsync(inv.CustomerId, NotificationType.CashConfirmed, "Cash payment selected",
                $"Cash selected for {codeLabel} ({inv.TotalMinor / 100m:0.00} EGP). Waiting for provider to confirm cash receipt.",
                customerDeepLink, ct);
            await NotifyInvoiceCounterpartAsync(inv, NotificationType.CashConfirmed, "Customer selected Cash payment",
                $"Customer selected Cash ({inv.TotalMinor / 100m:0.00} EGP) for {codeLabel}. Collect the cash and confirm receipt to complete the job.",
                ct, providerDeepLink);
        }

        await BroadcastInvoicePartiesAsync(inv, "cash_selected", ct);
        return payment;
    }

    // ---- Stripe Payment Element, Hosted Checkout & Webhook ----
    public StripeConfigDto GetStripeConfig() =>
        new(stripe?.IsConfigured == true, stripe?.PublishableKey ?? string.Empty, stripe?.Currency ?? "egp");

    public async Task<StripePaymentIntentDto> CreateStripeIntentAsync(Guid userId, Guid invoiceId, CancellationToken ct = default)
    {
        if (stripe is not { IsConfigured: true })
            throw new DomainException("stripe.not_configured", "Stripe payment gateway is not configured.");

        var inv = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new DomainException("payment.invoice_not_found", "Invoice not found.");
        if (inv.CustomerId != userId)
            throw new DomainException("auth.forbidden", "This invoice is not yours.");
        if (inv.Status == InvoiceStatus.Paid)
            throw new DomainException("payment.already_paid", "Invoice is already paid.");

        var customerEmail = await db.Users.Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(ct);
        var chargeMinor = Math.Max(inv.TotalMinor, 3000L);

        var intent = await stripe.CreatePaymentIntentAsync(inv.Id, inv.Number, userId, customerEmail, chargeMinor, ct);

        var pending = await db.Payments.FirstOrDefaultAsync(
            p => (p.RequestId == inv.RequestId && inv.RequestId != null || p.BookingId == inv.BookingId && inv.BookingId != null)
                 && p.PayerId == userId
                 && p.Method == PaymentMethodType.Stripe
                 && p.Status == PaymentStatus.Pending,
            ct);

        if (pending is null)
        {
            pending = new Payment
            {
                RequestId = inv.RequestId,
                BookingId = inv.BookingId,
                PayerId = userId,
                Method = PaymentMethodType.Stripe,
                MethodReference = "stripe_elements",
                AmountMinor = inv.TotalMinor,
                Status = PaymentStatus.Pending,
                GatewayTransactionId = intent.PaymentIntentId
            };
            db.Payments.Add(pending);
        }
        else
        {
            pending.AmountMinor = inv.TotalMinor;
            pending.GatewayTransactionId = intent.PaymentIntentId;
            pending.MethodReference = "stripe_elements";
        }

        await db.SaveChangesAsync(ct);
        return new StripePaymentIntentDto(
            intent.PaymentIntentId,
            intent.ClientSecret,
            stripe.PublishableKey,
            chargeMinor,
            intent.Currency,
            inv.Id,
            inv.Number);
    }

    public async Task<StripeCheckoutSessionDto> CreateStripeCheckoutSessionAsync(Guid userId, Guid invoiceId, string returnBaseUrl, CancellationToken ct = default)
    {
        if (stripe is not { IsConfigured: true })
            throw new DomainException("stripe.not_configured", "Stripe payment gateway is not configured.");

        var inv = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new DomainException("payment.invoice_not_found", "Invoice not found.");
        if (inv.CustomerId != userId)
            throw new DomainException("auth.forbidden", "This invoice is not yours.");
        if (inv.Status == InvoiceStatus.Paid)
            throw new DomainException("payment.already_paid", "Invoice is already paid.");

        var customerEmail = await db.Users.Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(ct);
        var chargeMinor = Math.Max(inv.TotalMinor, 3000L);

        var session = await stripe.CreateCheckoutSessionAsync(
            inv.Id, inv.Number, inv.RequestId, userId, customerEmail, chargeMinor, returnBaseUrl, ct);

        var pending = await db.Payments.FirstOrDefaultAsync(
            p => (p.RequestId == inv.RequestId && inv.RequestId != null || p.BookingId == inv.BookingId && inv.BookingId != null)
                 && p.PayerId == userId
                 && p.Method == PaymentMethodType.Stripe
                 && p.Status == PaymentStatus.Pending,
            ct);

        if (pending is null)
        {
            pending = new Payment
            {
                RequestId = inv.RequestId,
                BookingId = inv.BookingId,
                PayerId = userId,
                Method = PaymentMethodType.Stripe,
                MethodReference = "stripe_checkout",
                AmountMinor = inv.TotalMinor,
                Status = PaymentStatus.Pending,
                GatewayTransactionId = session.SessionId
            };
            db.Payments.Add(pending);
        }
        else
        {
            pending.AmountMinor = inv.TotalMinor;
            pending.GatewayTransactionId = session.SessionId;
            pending.MethodReference = "stripe_checkout";
        }

        await db.SaveChangesAsync(ct);
        return new StripeCheckoutSessionDto(session.SessionId, session.Url, inv.Id);
    }

    public async Task<PaymentDto> ConfirmStripePaymentAsync(Guid userId, Guid invoiceId, StripeConfirmRequest req, CancellationToken ct = default)
    {
        if (stripe is not { IsConfigured: true })
            throw new DomainException("stripe.not_configured", "Stripe payment gateway is not configured.");

        var inv = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw new DomainException("payment.invoice_not_found", "Invoice not found.");
        if (inv.CustomerId != userId)
            throw new DomainException("auth.forbidden", "This invoice is not yours.");

        if (inv.Status == InvoiceStatus.Paid)
        {
            await CompleteRequestUponSettlementAsync(inv, "payment.stripe.settled", userId, ct);
            await db.SaveChangesAsync(ct);
            await BroadcastInvoicePartiesAsync(inv, "stripe_settled", ct);
            var existingPaid = await db.Payments
                .Where(p => p.PayerId == userId && (p.RequestId == inv.RequestId && inv.RequestId != null || p.BookingId == inv.BookingId && inv.BookingId != null) && p.Status == PaymentStatus.Succeeded)
                .OrderByDescending(p => p.SettledAt ?? p.CreatedAt)
                .FirstOrDefaultAsync(ct);
            if (existingPaid is not null)
                return Mappings.Payment(existingPaid);
        }

        StripeGatewayVerificationResult verified;
        if (!string.IsNullOrWhiteSpace(req.CheckoutSessionId))
        {
            verified = await stripe.VerifyCheckoutSessionAsync(req.CheckoutSessionId, ct);
        }
        else if (!string.IsNullOrWhiteSpace(req.PaymentIntentId))
        {
            verified = await stripe.VerifyPaymentIntentAsync(req.PaymentIntentId, ct);
        }
        else
        {
            throw new DomainException("stripe.missing_reference", "Provide either paymentIntentId or checkoutSessionId.");
        }

        if (verified.InvoiceId.HasValue && verified.InvoiceId.Value != inv.Id)
            throw new DomainException("stripe.invoice_mismatch", "Stripe transaction belongs to a different invoice.");

        if (verified.Succeeded)
        {
            var settled = await SettleStripeInvoiceAsync(inv, verified.TransactionId, ct);
            return Mappings.Payment(settled);
        }

        var payment = await FindOrCreateStripePaymentAsync(inv, verified.TransactionId, ct);
        if (verified.Status is "processing" or "requires_action")
        {
            payment.Status = PaymentStatus.Pending;
            await db.SaveChangesAsync(ct);
            return Mappings.Payment(payment);
        }

        payment.Status = PaymentStatus.Failed;
        payment.FailureReason = verified.FailureReason ?? $"Stripe status: {verified.Status}";
        await db.SaveChangesAsync(ct);
        await notifier.NotifyUserAsync(inv.CustomerId, NotificationType.PaymentFailed, "Stripe payment failed",
            payment.FailureReason, $"invoice:{inv.Id}", ct);
        return Mappings.Payment(payment);
    }

    public async Task HandleStripeWebhookAsync(string rawJson, string signatureHeader, CancellationToken ct = default)
    {
        if (stripe is null)
            throw new DomainException("stripe.not_configured", "Stripe payment gateway is not configured.");

        var evt = stripe.ParseVerifiedWebhookEvent(rawJson, signatureHeader);
        if (!evt.InvoiceId.HasValue) return;

        var inv = await db.Invoices.FirstOrDefaultAsync(i => i.Id == evt.InvoiceId.Value, ct);
        if (inv is null) return;

        if (evt.Succeeded)
        {
            await SettleStripeInvoiceAsync(inv, evt.TransactionId, ct);
            return;
        }

        if (string.Equals(evt.Status, "failed", StringComparison.OrdinalIgnoreCase) && inv.Status != InvoiceStatus.Paid)
        {
            var payment = await FindOrCreateStripePaymentAsync(inv, evt.TransactionId, ct);
            payment.Status = PaymentStatus.Failed;
            payment.FailureReason = evt.FailureReason ?? "Stripe payment failed.";
            await db.SaveChangesAsync(ct);
            await notifier.NotifyUserAsync(inv.CustomerId, NotificationType.PaymentFailed, "Stripe payment failed",
                payment.FailureReason, $"invoice:{inv.Id}", ct);
        }
    }

    private async Task<Payment> SettleStripeInvoiceAsync(Invoice inv, string transactionId, CancellationToken ct)
    {
        var payment = await FindOrCreateStripePaymentAsync(inv, transactionId, ct);
        var wasAlreadyPaid = inv.Status == InvoiceStatus.Paid && payment.Status == PaymentStatus.Succeeded;

        payment.Method = PaymentMethodType.Stripe;
        payment.Status = PaymentStatus.Succeeded;
        payment.SettledAt ??= clock.UtcNow;
        if (!string.IsNullOrWhiteSpace(transactionId))
            payment.GatewayTransactionId = transactionId;

        inv.Method = PaymentMethodType.Stripe;
        inv.Status = InvoiceStatus.Paid;
        inv.CustomerCashConfirmed = false;

        await SupersedePendingCashAsync(inv, "Superseded by Stripe payment", ct);

        if (inv.RequestId is not null)
        {
            var reqRef = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == inv.RequestId, ct);
            if (reqRef is not null)
            {
                reqRef.PaymentMethod = PaymentMethodType.Stripe;
                reqRef.CustomerCashConfirmed = false;
            }
        }

        await CreditProviderAsync(inv, payment, ct);
        var completedReq = await CompleteRequestUponSettlementAsync(inv, "payment.stripe.settled", inv.CustomerId, ct);
        await db.SaveChangesAsync(ct);

        if (!wasAlreadyPaid)
        {
            var customerDeepLink = inv.RequestId is not null ? $"C15?id={inv.RequestId}" : $"invoice:{inv.Id}";
            var providerDeepLink = inv.RequestId is not null ? $"request:{inv.RequestId}?done=1" : null;
            var codeLabel = completedReq?.Code ?? inv.Number;

            await notifier.NotifyUserAsync(inv.CustomerId, NotificationType.PaymentVerified, "Stripe payment confirmed — Request completed",
                completedReq?.Status == RequestStatus.Completed
                    ? $"Stripe payment for {inv.Number} ({inv.TotalMinor / 100m:0.00} EGP) succeeded. Request {codeLabel} is now complete."
                    : $"Stripe payment for {inv.Number} ({inv.TotalMinor / 100m:0.00} EGP) succeeded.",
                customerDeepLink, ct);
            await NotifyInvoiceCounterpartAsync(inv, NotificationType.StatusCompleted, "Customer paid via Stripe — Job completed",
                completedReq?.Status == RequestStatus.Completed
                    ? $"Invoice {inv.Number} ({inv.SubtotalMinor / 100m:0.00} EGP net) was paid via Stripe and credited to your wallet. Job {codeLabel} is now completed."
                    : $"Invoice {inv.Number} ({inv.SubtotalMinor / 100m:0.00} EGP net) was paid via Stripe and credited to your wallet.",
                ct, providerDeepLink);
        }

        await BroadcastInvoicePartiesAsync(inv, "stripe_settled", ct);
        return payment;
    }

    private async Task<ServiceRequest?> CompleteRequestUponSettlementAsync(Invoice inv, string eventNote, Guid? actorId, CancellationToken ct)
    {
        if (inv.RequestId is not Guid reqId) return null;
        var r = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == reqId, ct);
        if (r is null) return null;

        if (r.AssignedProviderId is not null
            && r.Status is not (RequestStatus.Completed or RequestStatus.Cancelled or RequestStatus.Searching or RequestStatus.Offered or RequestStatus.NoProviders))
        {
            r.Status = StateMachines.Request.Transition(r.Status, RequestStatus.Completed);
            r.CompletedAt ??= clock.UtcNow;
            var prof = await db.ProviderProfiles.FirstOrDefaultAsync(p => p.UserId == r.AssignedProviderId.Value, ct);
            if (prof is not null) prof.CompletedJobs++;
            db.RequestEvents.Add(new RequestEvent
            {
                RequestId = r.Id,
                Status = RequestStatus.Completed,
                Note = eventNote,
                ActorId = actorId,
                At = clock.UtcNow
            });
        }
        return r;
    }

    private async Task SupersedePendingCashAsync(Invoice inv, string reason, CancellationToken ct)
    {
        var pendingCash = await db.Payments
            .Where(p => p.Method == PaymentMethodType.Cash
                        && p.Status == PaymentStatus.Pending
                        && ((inv.RequestId != null && p.RequestId == inv.RequestId) || (inv.BookingId != null && p.BookingId == inv.BookingId)))
            .ToListAsync(ct);
        foreach (var p in pendingCash)
        {
            p.Status = PaymentStatus.Failed;
            p.FailureReason = reason;
        }
        if (inv.RequestId is Guid reqId)
        {
            var pendingReviews = await db.PaymentReviews
                .Where(pr => pr.RequestId == reqId && pr.Status == PaymentReviewStatus.Pending)
                .ToListAsync(ct);
            foreach (var pr in pendingReviews)
            {
                pr.Status = PaymentReviewStatus.Resolved;
                pr.Note = reason;
            }
        }
    }

    private async Task BroadcastInvoicePartiesAsync(Invoice inv, string state, CancellationToken ct)
    {
        var payload = new
        {
            invoiceId = inv.Id,
            requestId = inv.RequestId,
            bookingId = inv.BookingId,
            status = inv.Status.ToString(),
            method = inv.Method?.ToString(),
            customerCashConfirmed = inv.CustomerCashConfirmed,
            state
        };
        await notifier.BroadcastUserEventAsync(inv.CustomerId, "payment.updated", payload, ct);
        if (inv.RequestId is Guid reqId)
        {
            var r = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == reqId, ct);
            var reqPayload = new { requestId = reqId, status = r?.Status.ToString(), invoiceStatus = inv.Status.ToString(), method = inv.Method?.ToString() };
            await notifier.BroadcastUserEventAsync(inv.CustomerId, "request.updated", reqPayload, ct);
            if (r?.AssignedProviderId is Guid provId)
            {
                await notifier.BroadcastUserEventAsync(provId, "payment.updated", payload, ct);
                await notifier.BroadcastUserEventAsync(provId, "request.updated", reqPayload, ct);
            }
        }
        else if (inv.BookingId is Guid bId)
        {
            var b = await db.Bookings.FirstOrDefaultAsync(x => x.Id == bId, ct);
            if (b is not null)
            {
                var c = await db.ServiceCenters.FirstOrDefaultAsync(x => x.Id == b.CenterId, ct);
                if (c is not null)
                    await notifier.BroadcastUserEventAsync(c.OwnerId, "payment.updated", payload, ct);
            }
        }
    }

    private async Task<Payment> FindOrCreateStripePaymentAsync(Invoice inv, string transactionId, CancellationToken ct)
    {
        Payment? payment = null;
        if (!string.IsNullOrWhiteSpace(transactionId))
        {
            payment = await db.Payments.FirstOrDefaultAsync(p => p.GatewayTransactionId == transactionId, ct);
        }
        payment ??= await db.Payments
            .Where(p => p.PayerId == inv.CustomerId
                        && p.Method == PaymentMethodType.Stripe
                        && (p.RequestId == inv.RequestId && inv.RequestId != null || p.BookingId == inv.BookingId && inv.BookingId != null))
            .OrderByDescending(p => p.Status == PaymentStatus.Pending)
            .ThenByDescending(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (payment is null)
        {
            payment = new Payment
            {
                RequestId = inv.RequestId,
                BookingId = inv.BookingId,
                PayerId = inv.CustomerId,
                Method = PaymentMethodType.Stripe,
                MethodReference = "stripe",
                AmountMinor = inv.TotalMinor,
                Status = PaymentStatus.Pending,
                GatewayTransactionId = string.IsNullOrWhiteSpace(transactionId) ? null : transactionId
            };
            db.Payments.Add(payment);
        }
        return payment;
    }

    private async Task NotifyInvoiceCounterpartAsync(Invoice inv, NotificationType type, string title, string body, CancellationToken ct, string? deepLinkOverride = null)
    {
        if (inv.RequestId is not null)
        {
            var r = await db.ServiceRequests.FirstOrDefaultAsync(x => x.Id == inv.RequestId, ct);
            if (r?.AssignedProviderId is not null)
                await notifier.NotifyUserAsync(r.AssignedProviderId.Value, type, title, body, deepLinkOverride ?? $"request:{r.Id}", ct);
        }
        else if (inv.BookingId is not null)
        {
            var b = await db.Bookings.FirstOrDefaultAsync(x => x.Id == inv.BookingId, ct);
            if (b is not null)
            {
                var c = await db.ServiceCenters.FirstOrDefaultAsync(x => x.Id == b.CenterId, ct);
                if (c is not null)
                    await notifier.NotifyUserAsync(c.OwnerId, type, title, body, deepLinkOverride ?? $"booking:{b.Id}", ct);
            }
        }
    }

    // ---- Wallet ----
    public async Task<WalletDto> WalletAsync(Guid userId, CancellationToken ct = default)
    {
        var wallet = await db.Wallets.FirstOrDefaultAsync(w => w.UserId == userId, ct);
        if (wallet is null) return new WalletDto(Guid.Empty, 0, []);
        var entries = await db.WalletEntries.Where(e => e.WalletId == wallet.Id).OrderByDescending(e => e.At)
            .Select(e => Mappings.WalletEntry(e)).ToListAsync(ct);
        return new WalletDto(wallet.Id, entries.Sum(e => e.AmountMinor), entries);
    }

    public async Task<EarningsDto> EarningsAsync(Guid userId, CancellationToken ct = default)
    {
        var wallet = await db.Wallets.FirstOrDefaultAsync(w => w.UserId == userId, ct);
        var entries = wallet is null ? [] : await db.WalletEntries.Where(e => e.WalletId == wallet.Id).ToListAsync(ct);
        var profile = await db.ProviderProfiles.FirstOrDefaultAsync(p => p.UserId == userId, ct);
        var available = entries.Sum(e => e.AmountMinor);
        var lifetime = entries.Where(e => e.Type == WalletEntryType.JobEarning).Sum(e => e.AmountMinor);
        return new EarningsDto(available, lifetime, profile?.CompletedJobs ?? 0, profile?.Rating ?? 0, profile?.RatingCount ?? 0);
    }

    // ---- Bank accounts ----
    public async Task<IReadOnlyList<BankAccountDto>> BankAccountsAsync(Guid userId, CancellationToken ct = default) =>
        await db.BankAccounts.Where(b => b.UserId == userId).Select(b => Mappings.BankAccount(b)).ToListAsync(ct);

    public async Task<BankAccountDto> AddBankAccountAsync(Guid userId, AddBankAccountRequest req, CancellationToken ct = default)
    {
        var compact = new string(req.Iban.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (!Rules.IbanValid(compact)) throw new DomainException("payment.iban_invalid", "Invalid Egyptian IBAN.");
        var bank = await db.Banks.FirstOrDefaultAsync(b => b.Code == req.BankCode, ct)
            ?? throw new DomainException("payment.bank_invalid", "Unknown bank.");
        var account = new BankAccount
        {
            UserId = userId, HolderName = req.HolderName.Trim(), BankName = bank.NameEn,
            IbanLast4 = compact[^4..], IbanEncrypted = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(compact)),
            IsDefault = req.IsDefault || !await db.BankAccounts.AnyAsync(b => b.UserId == userId, ct),
            IsVerified = true
        };
        db.BankAccounts.Add(account);
        await db.SaveChangesAsync(ct);
        return Mappings.BankAccount(account);
    }

    // ---- Withdrawals ----
    public async Task<WithdrawalDto> WithdrawAsync(Guid userId, WithdrawRequest req, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(req.IdempotencyKey))
        {
            var dup = await db.Withdrawals.FirstOrDefaultAsync(w => w.IdempotencyKey == req.IdempotencyKey, ct);
            if (dup is not null) return Mappings.Withdrawal(dup);
        }
        var (s, _) = await settings.CurrentAsync(ct);
        if (req.AmountMinor < s.MinWithdrawalMinor)
            throw new DomainException("withdrawal.below_minimum", $"Minimum withdrawal is {s.MinWithdrawalMinor / 100m:0.00} EGP.");
        var wallet = await db.Wallets.FirstOrDefaultAsync(w => w.UserId == userId, ct);
        var balance = wallet is null ? 0 : await db.WalletEntries.Where(e => e.WalletId == wallet.Id).SumAsync(e => e.AmountMinor, ct);
        if (balance < req.AmountMinor) throw new DomainException("withdrawal.insufficient", "Insufficient wallet balance.");
        var account = await db.BankAccounts.FirstOrDefaultAsync(b => b.UserId == userId && b.IsDefault && b.IsVerified, ct)
            ?? throw new DomainException("withdrawal.bank_required", "A verified default bank account is required.");
        var w = new Withdrawal
        {
            Code = await Codes.NextAsync(db, "WD", ct), UserId = userId, BankAccountId = account.Id,
            AmountMinor = req.AmountMinor, FeeMinor = s.WithdrawalFeeMinor, NetMinor = req.AmountMinor - s.WithdrawalFeeMinor,
            IdempotencyKey = req.IdempotencyKey
        };
        db.Withdrawals.Add(w);
        db.WithdrawalEvents.Add(new WithdrawalEvent { WithdrawalId = w.Id, Status = w.Status, At = clock.UtcNow });
        await db.SaveChangesAsync(ct);
        return Mappings.Withdrawal(w);
    }

    public async Task<IReadOnlyList<WithdrawalDto>> WithdrawalsAsync(Guid userId, CancellationToken ct = default) =>
        await db.Withdrawals.Where(w => w.UserId == userId).OrderByDescending(w => w.CreatedAt)
            .Select(w => Mappings.Withdrawal(w)).ToListAsync(ct);

    private static string BrandOf(string digits) => digits.StartsWith('4') ? "Visa"
        : digits.StartsWith("5") ? "Mastercard" : digits.StartsWith("3") ? "Amex" : "Card";
}
