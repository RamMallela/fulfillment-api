using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fulfillment.Core;

public sealed record SendResult(bool Ok, string? Error = null);

/// <summary>Sends one event to one subscriber. The HTTP sender is below; tests and the demo use their own.</summary>
public interface IWebhookSender
{
    Task<SendResult> Send(WebhookSubscription subscription, WebhookPayload payload, CancellationToken ct);
}

/// <summary>What a subscriber receives: the event and the order as it was when the event happened.</summary>
public sealed record WebhookPayload(string Id, string Type, DateTimeOffset At, Order Order);

public sealed class DispatcherOptions
{
    public int BatchSize { get; set; } = 50;
    /// <summary>Attempts before a delivery is given up as dead.</summary>
    public int MaxAttempts { get; set; } = 8;
    public TimeSpan BaseDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxDelay { get; set; } = TimeSpan.FromMinutes(5);
    /// <summary>Spread each delay by up to this fraction either way, so retries from many deliveries don't arrive together.</summary>
    public double Jitter { get; set; } = 0.2;
}

/// <summary>
/// Works through the outbox: every pending delivery that's due is sent, and failures are retried with
/// exponential backoff until they succeed or run out of attempts. Because deliveries are written in the
/// same commit as the order change, a crash between the change and the send loses nothing: the next run
/// finds the delivery still pending. That makes delivery at-least-once, so payloads carry an event id
/// subscribers can use to ignore duplicates.
/// </summary>
public sealed class OutboxDispatcher(IFulfillmentStore store, IWebhookSender sender, TimeProvider clock, DispatcherOptions? options = null, Random? random = null)
{
    readonly DispatcherOptions _opt = options ?? new();
    readonly Random _random = random ?? Random.Shared;

    /// <summary>Delay before attempt n + 1 after n failures: base × 2^(n-1), capped, with jitter.</summary>
    public TimeSpan Backoff(int failures)
    {
        var raw = Math.Min(_opt.MaxDelay.TotalMilliseconds, _opt.BaseDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, failures - 1)));
        var spread = 1 + _opt.Jitter * (_random.NextDouble() * 2 - 1);
        return TimeSpan.FromMilliseconds(raw * spread);
    }

    /// <summary>Sends every delivery that's due now. Returns how many were attempted.</summary>
    public async Task<int> RunOnce(CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        var due = await store.DueDeliveries(now, _opt.BatchSize, ct);
        if (due.Count == 0) return 0;
        var subs = (await store.Subscriptions(ct)).ToDictionary(s => s.Id);

        foreach (var d in due)
        {
            using var activity = Telemetry.Source.StartActivity("DeliverWebhook");
            activity?.SetTag("delivery.id", d.Id);
            var evt = await store.GetEvent(d.EventId, ct);
            if (evt is null || !subs.TryGetValue(d.SubscriptionId, out var sub))
            {
                await store.UpdateDelivery(d with { State = DeliveryState.Dead, LastError = "Event or subscription no longer exists." }, ct);
                continue;
            }
            var order = await store.GetOrder(evt.OrderId, ct);
            var payload = new WebhookPayload(evt.Id, evt.Type, evt.At, order ?? throw new InvalidOperationException($"Order {evt.OrderId} vanished."));

            SendResult result;
            try { result = await sender.Send(sub, payload, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { result = new SendResult(false, ex.Message); }

            Telemetry.Totals.Attempt(result.Ok);
            var attempts = d.Attempts + 1;
            var after = clock.GetUtcNow();
            var next = result.Ok
                ? d with { State = DeliveryState.Delivered, Attempts = attempts, DeliveredAt = after, LastError = null }
                : attempts >= _opt.MaxAttempts
                    ? d with { State = DeliveryState.Dead, Attempts = attempts, LastError = result.Error }
                    : d with { Attempts = attempts, NextAttemptAt = after + Backoff(attempts), LastError = result.Error };
            await store.UpdateDelivery(next, ct);
        }
        return due.Count;
    }
}

/// <summary>
/// Signs webhook bodies the way Stripe-style receivers expect: HMAC-SHA256 over "timestamp.body" with the
/// subscription's secret, sent as "Fulfillment-Signature: t=..., v1=...". The timestamp lets receivers
/// refuse old replays.
/// </summary>
public static class WebhookSignature
{
    public const string Header = "Fulfillment-Signature";

    public static string Sign(string secret, long unixSeconds, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{unixSeconds}.{body}"));
        return $"t={unixSeconds},v1={Convert.ToHexStringLower(mac)}";
    }

    /// <summary>Checks a signature header against the body, in constant time, within a tolerance window.</summary>
    public static bool Verify(string secret, string header, string body, DateTimeOffset now, TimeSpan tolerance)
    {
        var parts = header.Split(',').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0].Trim(), p => p[1].Trim());
        if (!parts.TryGetValue("t", out var t) || !long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var ts) || !parts.TryGetValue("v1", out var v1)) return false;
        if (Math.Abs(now.ToUnixTimeSeconds() - ts) > tolerance.TotalSeconds) return false;
        var signed = Sign(secret, ts, body);
        var expected = signed[(signed.IndexOf("v1=", StringComparison.Ordinal) + 3)..];
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(v1));
    }
}

/// <summary>Posts signed JSON to the subscriber's URL. Any 2xx counts as delivered.</summary>
public sealed class HttpWebhookSender(HttpClient http, TimeProvider clock) : IWebhookSender
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    public async Task<SendResult> Send(WebhookSubscription subscription, WebhookPayload payload, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(payload, Json);
        using var req = new HttpRequestMessage(HttpMethod.Post, subscription.Url) { Content = new StringContent(body, Encoding.UTF8) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        req.Headers.Add(WebhookSignature.Header, WebhookSignature.Sign(subscription.Secret, clock.GetUtcNow().ToUnixTimeSeconds(), body));
        req.Headers.Add("Fulfillment-Event-Id", payload.Id);
        using var res = await http.SendAsync(req, ct);
        return res.IsSuccessStatusCode ? new SendResult(true) : new SendResult(false, $"HTTP {(int)res.StatusCode}");
    }
}
