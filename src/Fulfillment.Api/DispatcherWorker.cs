using Fulfillment.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Fulfillment.Api;

/// <summary>When the outbox dispatcher last finished a pass, for the readiness check.</summary>
public sealed class DispatcherHeartbeat
{
    long _ticks;
    public DateTimeOffset? Last => Interlocked.Read(ref _ticks) is var t and > 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;
    public void Beat(DateTimeOffset at) => Interlocked.Exchange(ref _ticks, at.UtcTicks);
}

/// <summary>Runs the outbox dispatcher in the background for the life of the app.</summary>
public sealed partial class DispatcherWorker(ITenantDirectory tenants, IWebhookSender sender, TimeProvider clock, IOptions<DispatcherSettings> settings, DispatcherHeartbeat heartbeat, ILogger<DispatcherWorker> log) : BackgroundService
{
    readonly Dictionary<string, OutboxDispatcher> _dispatchers = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var s = settings.Value;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(s.IntervalMs), clock);
        do
        {
            try
            {
                // One pass covers every tenant's outbox.
                var n = 0;
                foreach (var tenant in await tenants.ListTenants(stoppingToken))
                {
                    if (!_dispatchers.TryGetValue(tenant.Id, out var dispatcher))
                        _dispatchers[tenant.Id] = dispatcher = new OutboxDispatcher(tenants.StoreFor(tenant.Id), sender, clock,
                            new DispatcherOptions { MaxAttempts = s.MaxAttempts, BaseDelay = TimeSpan.FromMilliseconds(s.BaseDelayMs) });
                    n += await dispatcher.RunOnce(stoppingToken);
                }
                if (n > 0) Sent(log, n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad pass shouldn't stop deliveries for good; the rows are still pending.
                PassFailed(log, ex);
            }
            heartbeat.Beat(clock.GetUtcNow());
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Outbox pass attempted {Count} deliveries")]
    static partial void Sent(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox pass failed; pending deliveries will be retried")]
    static partial void PassFailed(ILogger logger, Exception ex);
}

/// <summary>Ready only while the dispatcher is running: a stalled dispatcher means webhooks pile up.</summary>
public sealed class DispatcherHealthCheck(DispatcherHeartbeat heartbeat, TimeProvider clock, IOptions<DispatcherSettings> settings) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var last = heartbeat.Last;
        var limit = TimeSpan.FromMilliseconds(settings.Value.IntervalMs * 10 + 5000);
        return Task.FromResult(last is { } t && clock.GetUtcNow() - t < limit
            ? HealthCheckResult.Healthy($"Last pass {t:O}")
            : HealthCheckResult.Unhealthy(last is null ? "The dispatcher hasn't run yet." : $"No pass since {last:O}."));
    }
}

/// <summary>Ready only while the storage answers: one cheap query, fine to probe often.</summary>
public sealed class StoreHealthCheck(ITenantDirectory tenants) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await tenants.Ping(cancellationToken);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HealthCheckResult.Unhealthy("The store isn't answering.", ex);
        }
    }
}
