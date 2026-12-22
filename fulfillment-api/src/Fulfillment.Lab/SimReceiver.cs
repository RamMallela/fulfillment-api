using System.Text.Json;
using Fulfillment.Core;

namespace Fulfillment.Lab;

/// <summary>
/// A client's webhook endpoint, in process. It can be down or fail its next few requests; when it accepts
/// one, it checks the HMAC signature over the exact body, as a real receiver would, and notices duplicates
/// by event id.
/// </summary>
public sealed class SimReceiver(TimeProvider clock) : IWebhookSender
{
    readonly Lock _gate = new();
    readonly HashSet<string> _seen = [];
    public bool Up { get; set; } = true;
    public int FailNext { get; set; }
    public List<ReceivedHook> Inbox { get; } = [];
    public List<ReceiverAttempt> Attempts { get; } = [];
    public int Failures { get; private set; }

    public Task<SendResult> Send(WebhookSubscription subscription, WebhookPayload payload, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        lock (_gate)
        {
            if (!Up || FailNext > 0)
            {
                if (FailNext > 0) FailNext--;
                Failures++;
                Attempts.Add(new ReceiverAttempt(payload.Id, payload.Type, payload.Order.Id, now, false, "HTTP 503"));
                return Task.FromResult(new SendResult(false, "HTTP 503"));
            }
            var body = JsonSerializer.Serialize(payload, LabJson.Default.WebhookPayload);
            var header = WebhookSignature.Sign(subscription.Secret, now.ToUnixTimeSeconds(), body);
            var signatureOk = WebhookSignature.Verify(LabSession.Secret, header, body, now, TimeSpan.FromMinutes(5));
            Inbox.Add(new ReceivedHook(payload.Id, payload.Type, payload.Order.Id, payload.Order.Status, now, signatureOk, !_seen.Add(payload.Id)));
            Attempts.Add(new ReceiverAttempt(payload.Id, payload.Type, payload.Order.Id, now, true, null));
            return Task.FromResult(new SendResult(true));
        }
    }
}
