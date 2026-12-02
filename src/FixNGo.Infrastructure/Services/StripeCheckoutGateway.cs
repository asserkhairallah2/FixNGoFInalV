using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FixNGo.Application.Interfaces;
using FixNGo.Domain;
using Microsoft.Extensions.Logging;

namespace FixNGo.Infrastructure.Services;

public sealed class StripeOptions
{
    public string PublishableKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    public string Currency { get; set; } = "egp";
    public int WebhookToleranceSeconds { get; set; } = 300;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(PublishableKey) && !string.IsNullOrWhiteSpace(SecretKey);
}

/// <summary>
/// Stripe REST v1 client (PaymentIntents, Checkout Sessions, and RFC-exact HMAC-SHA256 Webhook verification).
/// </summary>
public sealed class StripeCheckoutGateway(
    HttpClient http,
    StripeOptions options,
    IClock clock,
    ILogger<StripeCheckoutGateway> logger) : IStripeCheckoutGateway
{
    private const string BaseUrl = "https://api.stripe.com/v1";

    public bool IsConfigured => options.IsConfigured;
    public string PublishableKey => options.PublishableKey;
    public string Currency => string.IsNullOrWhiteSpace(options.Currency) ? "egp" : options.Currency.Trim().ToLowerInvariant();

    public async Task<StripeGatewayIntentResult> CreatePaymentIntentAsync(
        Guid invoiceId,
        string invoiceNumber,
        Guid customerId,
        string? customerEmail,
        long amountMinor,
        CancellationToken ct = default)
    {
        EnsureConfigured();

        var pairs = new List<KeyValuePair<string, string>>
        {
            new("amount", amountMinor.ToString(CultureInfo.InvariantCulture)),
            new("currency", Currency),
            new("automatic_payment_methods[enabled]", "true"),
            new("description", $"FixNGo Invoice {invoiceNumber}"),
            new("metadata[invoiceId]", invoiceId.ToString()),
            new("metadata[invoiceNumber]", invoiceNumber),
            new("metadata[customerId]", customerId.ToString())
        };
        if (!string.IsNullOrWhiteSpace(customerEmail) && customerEmail.Contains('@'))
        {
            pairs.Add(new("receipt_email", customerEmail.Trim()));
        }

        using var doc = await SendStripePostAsync($"{BaseUrl}/payment_intents", pairs, ct);
        var root = doc.RootElement;
        var id = root.GetProperty("id").GetString() ?? throw new DomainException("stripe.invalid_response", "Missing Stripe PaymentIntent ID.");
        var secret = root.GetProperty("client_secret").GetString() ?? throw new DomainException("stripe.invalid_response", "Missing Stripe client secret.");
        var status = root.TryGetProperty("status", out var st) ? st.GetString() ?? "requires_payment_method" : "requires_payment_method";
        var amount = root.TryGetProperty("amount", out var am) ? am.GetInt64() : amountMinor;
        var cur = root.TryGetProperty("currency", out var cu) ? cu.GetString() ?? Currency : Currency;

        logger.LogInformation("Created Stripe PaymentIntent {PaymentIntentId} for invoice {InvoiceNumber} ({Amount} {Currency})", id, invoiceNumber, amount, cur);
        return new StripeGatewayIntentResult(id, secret, status, amount, cur);
    }

    public async Task<StripeGatewaySessionResult> CreateCheckoutSessionAsync(
        Guid invoiceId,
        string invoiceNumber,
        Guid? requestId,
        Guid customerId,
        string? customerEmail,
        long amountMinor,
        string returnBaseUrl,
        CancellationToken ct = default)
    {
        EnsureConfigured();

        var cleanBase = (string.IsNullOrWhiteSpace(returnBaseUrl) ? "https://depi-v2.nerot.dev" : returnBaseUrl.Trim()).TrimEnd('/');
        var reqPart = requestId.HasValue ? $"id={requestId.Value}&" : string.Empty;
        var successUrl = $"{cleanBase}/#/C15?{reqPart}invoiceId={invoiceId}&stripe_session_id={{CHECKOUT_SESSION_ID}}";
        var cancelUrl = $"{cleanBase}/#/C14?{reqPart}invoiceId={invoiceId}";

        var pairs = new List<KeyValuePair<string, string>>
        {
            new("mode", "payment"),
            new("success_url", successUrl),
            new("cancel_url", cancelUrl),
            new("client_reference_id", invoiceId.ToString()),
            new("metadata[invoiceId]", invoiceId.ToString()),
            new("metadata[invoiceNumber]", invoiceNumber),
            new("metadata[customerId]", customerId.ToString()),
            new("payment_intent_data[metadata][invoiceId]", invoiceId.ToString()),
            new("payment_intent_data[metadata][invoiceNumber]", invoiceNumber),
            new("payment_intent_data[metadata][customerId]", customerId.ToString()),
            new("line_items[0][quantity]", "1"),
            new("line_items[0][price_data][currency]", Currency),
            new("line_items[0][price_data][unit_amount]", amountMinor.ToString(CultureInfo.InvariantCulture)),
            new("line_items[0][price_data][product_data][name]", $"FixNGo Roadside Service — {invoiceNumber}"),
            new("line_items[0][price_data][product_data][description]", "24/7 Verified Roadside Assistance & Auto Care")
        };
        if (!string.IsNullOrWhiteSpace(customerEmail) && customerEmail.Contains('@'))
        {
            pairs.Add(new("customer_email", customerEmail.Trim()));
        }

        using var doc = await SendStripePostAsync($"{BaseUrl}/checkout/sessions", pairs, ct);
        var root = doc.RootElement;
        var sessionId = root.GetProperty("id").GetString() ?? throw new DomainException("stripe.invalid_response", "Missing Stripe Checkout Session ID.");
        var url = root.GetProperty("url").GetString() ?? throw new DomainException("stripe.invalid_response", "Missing Stripe Checkout URL.");

        logger.LogInformation("Created Stripe Checkout Session {SessionId} for invoice {InvoiceNumber}", sessionId, invoiceNumber);
        return new StripeGatewaySessionResult(sessionId, url);
    }

    public async Task<StripeGatewayVerificationResult> VerifyPaymentIntentAsync(string paymentIntentId, CancellationToken ct = default)
    {
        EnsureConfigured();
        if (string.IsNullOrWhiteSpace(paymentIntentId))
            throw new DomainException("stripe.invalid_intent", "PaymentIntent ID is required.");

        using var doc = await SendStripeGetAsync($"{BaseUrl}/payment_intents/{Uri.EscapeDataString(paymentIntentId.Trim())}", ct);
        return ParsePaymentIntentElement(doc.RootElement);
    }

    public async Task<StripeGatewayVerificationResult> VerifyCheckoutSessionAsync(string sessionId, CancellationToken ct = default)
    {
        EnsureConfigured();
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new DomainException("stripe.invalid_session", "Checkout Session ID is required.");

        using var doc = await SendStripeGetAsync($"{BaseUrl}/checkout/sessions/{Uri.EscapeDataString(sessionId.Trim())}", ct);
        return ParseCheckoutSessionElement(doc.RootElement);
    }

    public StripeGatewayVerificationResult ParseVerifiedWebhookEvent(string rawJson, string signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(options.WebhookSecret))
            throw new DomainException("stripe.webhook_not_configured", "Stripe webhook signing secret is not configured.");
        if (string.IsNullOrWhiteSpace(rawJson) || string.IsNullOrWhiteSpace(signatureHeader))
            throw new DomainException("stripe.webhook_invalid", "Missing Stripe webhook payload or signature.");

        VerifySignatureOrThrow(rawJson, signatureHeader, options.WebhookSecret, clock.UtcNow, options.WebhookToleranceSeconds);

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        var eventType = root.TryGetProperty("type", out var tp) ? tp.GetString() ?? string.Empty : string.Empty;
        if (!root.TryGetProperty("data", out var dataEl) || !dataEl.TryGetProperty("object", out var objEl))
            return new StripeGatewayVerificationResult(false, eventType, string.Empty, null, 0, null);

        return eventType switch
        {
            "payment_intent.succeeded" => ParsePaymentIntentElement(objEl),
            "payment_intent.payment_failed" => ParsePaymentIntentElement(objEl) with { Succeeded = false, Status = "failed" },
            "payment_intent.processing" => ParsePaymentIntentElement(objEl) with { Succeeded = false, Status = "processing" },
            "checkout.session.completed" => ParseCheckoutSessionElement(objEl),
            _ => new StripeGatewayVerificationResult(false, eventType, string.Empty, null, 0, null)
        };
    }

    public static string ComputeWebhookSignatureHeader(string rawJson, string secret, DateTime utcTimestamp)
    {
        var unix = new DateTimeOffset(DateTime.SpecifyKind(utcTimestamp, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var signedPayload = $"{unix}.{rawJson}";
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signedPayload));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"t={unix},v1={hex}";
    }

    private static void VerifySignatureOrThrow(string rawJson, string signatureHeader, string secret, DateTime nowUtc, int toleranceSeconds)
    {
        long? timestamp = null;
        var v1Signatures = new List<string>();

        foreach (var part in signatureHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var idx = part.IndexOf('=');
            if (idx <= 0) continue;
            var k = part[..idx].Trim();
            var v = part[(idx + 1)..].Trim();
            if (k == "t" && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTs))
                timestamp = parsedTs;
            else if (k == "v1" && !string.IsNullOrEmpty(v))
                v1Signatures.Add(v.ToLowerInvariant());
        }

        if (!timestamp.HasValue || v1Signatures.Count == 0)
            throw new DomainException("stripe.webhook_invalid", "Malformed Stripe-Signature header.");

        var nowUnix = new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        if (toleranceSeconds > 0 && Math.Abs(nowUnix - timestamp.Value) > toleranceSeconds)
            throw new DomainException("stripe.webhook_expired", "Stripe webhook timestamp is outside the allowed tolerance window.");

        var signedPayload = $"{timestamp.Value}.{rawJson}";
        var expectedHash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(signedPayload));
        var expectedHexBytes = Encoding.ASCII.GetBytes(Convert.ToHexString(expectedHash).ToLowerInvariant());

        var matched = false;
        foreach (var candidate in v1Signatures)
        {
            var candidateBytes = Encoding.ASCII.GetBytes(candidate);
            if (candidateBytes.Length == expectedHexBytes.Length &&
                CryptographicOperations.FixedTimeEquals(candidateBytes, expectedHexBytes))
            {
                matched = true;
                break;
            }
        }

        if (!matched)
            throw new DomainException("stripe.webhook_invalid", "Stripe webhook signature verification failed.");
    }

    private static StripeGatewayVerificationResult ParsePaymentIntentElement(JsonElement el)
    {
        var id = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
        var status = el.TryGetProperty("status", out var stEl) ? stEl.GetString() ?? string.Empty : string.Empty;
        var amount = el.TryGetProperty("amount", out var amEl) && amEl.ValueKind == JsonValueKind.Number ? amEl.GetInt64() : 0L;
        var invoiceId = ExtractInvoiceId(el);
        string? failure = null;
        if (el.TryGetProperty("last_payment_error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
        {
            failure = errEl.TryGetProperty("message", out var msgEl) ? msgEl.GetString() : null;
        }
        return new StripeGatewayVerificationResult(
            Succeeded: string.Equals(status, "succeeded", StringComparison.OrdinalIgnoreCase),
            Status: status,
            TransactionId: id,
            InvoiceId: invoiceId,
            AmountMinor: amount,
            FailureReason: failure);
    }

    private static StripeGatewayVerificationResult ParseCheckoutSessionElement(JsonElement el)
    {
        var sessionId = el.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? string.Empty : string.Empty;
        var paymentIntentId = el.TryGetProperty("payment_intent", out var piEl) && piEl.ValueKind == JsonValueKind.String
            ? piEl.GetString()
            : null;
        var paymentStatus = el.TryGetProperty("payment_status", out var psEl) ? psEl.GetString() ?? string.Empty : string.Empty;
        var amount = el.TryGetProperty("amount_total", out var amEl) && amEl.ValueKind == JsonValueKind.Number ? amEl.GetInt64() : 0L;
        var invoiceId = ExtractInvoiceId(el);
        if (!invoiceId.HasValue && el.TryGetProperty("client_reference_id", out var cref) && cref.ValueKind == JsonValueKind.String &&
            Guid.TryParse(cref.GetString(), out var parsedRef))
        {
            invoiceId = parsedRef;
        }

        var succeeded = string.Equals(paymentStatus, "paid", StringComparison.OrdinalIgnoreCase);
        return new StripeGatewayVerificationResult(
            Succeeded: succeeded,
            Status: paymentStatus,
            TransactionId: !string.IsNullOrWhiteSpace(paymentIntentId) ? paymentIntentId! : sessionId,
            InvoiceId: invoiceId,
            AmountMinor: amount,
            FailureReason: succeeded ? null : $"Checkout session payment status: {paymentStatus}");
    }

    private static Guid? ExtractInvoiceId(JsonElement el)
    {
        if (el.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object &&
            meta.TryGetProperty("invoiceId", out var invEl) && invEl.ValueKind == JsonValueKind.String &&
            Guid.TryParse(invEl.GetString(), out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
            throw new DomainException("stripe.not_configured", "Stripe payment gateway is not configured.");
    }

    private async Task<JsonDocument> SendStripePostAsync(string url, IEnumerable<KeyValuePair<string, string>> formFields, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.SecretKey.Trim());
        req.Content = new FormUrlEncodedContent(formFields);

        using var res = await http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            var errMsg = ExtractStripeErrorMessage(body) ?? $"Stripe API returned {(int)res.StatusCode}.";
            logger.LogWarning("Stripe POST {Url} failed ({Status}): {Error}", url, (int)res.StatusCode, errMsg);
            throw new DomainException("stripe.api_error", errMsg);
        }
        return JsonDocument.Parse(body);
    }

    private async Task<JsonDocument> SendStripeGetAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.SecretKey.Trim());

        using var res = await http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            var errMsg = ExtractStripeErrorMessage(body) ?? $"Stripe API returned {(int)res.StatusCode}.";
            logger.LogWarning("Stripe GET {Url} failed ({Status}): {Error}", url, (int)res.StatusCode, errMsg);
            throw new DomainException("stripe.api_error", errMsg);
        }
        return JsonDocument.Parse(body);
    }

    private static string? ExtractStripeErrorMessage(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object &&
                err.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
            {
                return msg.GetString();
            }
        }
        catch
        {
            // Ignore non-JSON error payloads
        }
        return null;
    }
}
