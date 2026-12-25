using System.Net.Http.Headers;
using Hisab.Domain;
using Microsoft.Extensions.Logging;

namespace Hisab.Infrastructure;

/// Relays exception.detected outbox events to the configured webhook.
/// At-least-once delivery with Idempotency-Key = outbox event id, so a
/// receiver that dedupes sees effectively-once. Failures back off
/// exponentially and dead-letter after max attempts for API replay.
public sealed class OutboxRelay(
    AlertStore store,
    HttpClient http,
    string? webhookUrl,
    ILogger<OutboxRelay> logger,
    int maxAttempts = AlertPolicy.DefaultMaxAttempts,
    int retryBaseSeconds = 30)
{
    public async Task<int> RelayOnceAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(webhookUrl)) return 0;
        await store.EnqueueDueDeliveriesAsync(ct);
        var due = await store.ClaimDueAsync(50, ct);
        var delivered = 0;
        foreach (var delivery in due)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl);
                request.Content = new StringContent(
                    delivery.Payload, System.Text.Encoding.UTF8, "application/json");
                request.Headers.Add("Idempotency-Key", delivery.OutboxEventId.ToString());
                request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Hisab", "1.0"));
                using var response = await http.SendAsync(request, ct);
                if (response.IsSuccessStatusCode)
                {
                    await store.MarkDeliveredAsync(delivery.DeliveryId, delivery.OutboxEventId, ct);
                    delivered++;
                    logger.LogInformation("Alert {EventId} delivered (attempt {Attempt})",
                        delivery.OutboxEventId, delivery.Attempts + 1);
                }
                else
                {
                    await FailAsync(delivery, $"Webhook returned {(int)response.StatusCode}", ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await FailAsync(delivery, ex.Message, ct);
            }
        }
        return delivered;
    }

    private async Task FailAsync(DueDelivery delivery, string error, CancellationToken ct)
    {
        var attempt = delivery.Attempts + 1;
        var backoff = AlertPolicy.Backoff(attempt, retryBaseSeconds);
        await store.MarkFailedAsync(delivery.DeliveryId, error, maxAttempts, backoff, ct);
        logger.LogWarning(
            "Alert {EventId} attempt {Attempt} failed: {Error}{Dead}",
            delivery.OutboxEventId, attempt, error,
            attempt >= maxAttempts ? " — dead-lettered, replay via API" : "");
    }
}
