using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ScreenTimeGuardian.Shared;

namespace ScreenTimeGuardian.Service;

/// <summary>
/// Outbound-only status reporter for Home Assistant (PLAN.md T2a, phase 1).
/// It POSTs to an HA webhook - the URL itself is the bearer secret and is
/// never logged. Failures use exponential backoff; no tight retry loop, no
/// second timer, and local lock behaviour never depends on this client.
/// </summary>
public sealed class HaStatusClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ILogger? _logger;
    private readonly HttpClient _http;
    private AppConfig _config;
    private DateTime _nextAllowedUtc = DateTime.MinValue;
    private int _failures;
    private string? _lastError;

    public HaStatusClient(ILogger? logger, AppConfig config, HttpMessageHandler? handler = null)
    {
        _logger = logger;
        _config = config;
        _http = new HttpClient(handler ?? new HttpClientHandler())
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
    }

    public void UpdateConfig(AppConfig config) => _config = config;

    public bool IsHealthy => string.IsNullOrEmpty(_lastError);

    public string? LastError => _lastError;

    /// <summary>
    /// True when the next POST is not currently throttled by backoff. The
    /// worker checks this before consuming a heartbeat slot, so a failed
    /// send cannot silently eat the heartbeat timer.
    /// </summary>
    public bool CanSend => DateTime.UtcNow >= _nextAllowedUtc;

    /// <summary>
    /// Send one status event. Returns false when sync is disabled, throttled
    /// after failures, or the POST failed. Never throws.
    /// </summary>
    public async Task<bool> SendAsync(
        string eventName,
        bool onBreak,
        double remainingSec,
        DateTime? breakEndUtc,
        CancellationToken cancellationToken = default)
    {
        if (!_config.HaStatusEnabled)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        if (now < _nextAllowedUtc)
        {
            return false; // backoff after failures - never spam HA
        }

        var payload = new
        {
            syncId = _config.SyncId,
            childKey = _config.ChildKey.Trim().ToLowerInvariant(),
            machineLabel = Environment.MachineName,
            @event = eventName,
            timestampUtc = now.ToString("o"),
            onBreak,
            remainingSec = Math.Round(Math.Max(0, remainingSec), 1),
            breakEndUtc = breakEndUtc?.ToString("o"),
            // Shared-pool fields: HA unions PC-window and tablet usage, so it
            // needs the window size and its exact start (null while on break).
            // Elapsed = window - remaining, clamped so drift/suspend can never
            // produce a future start.
            usageMinutes = Math.Max(1, _config.UsageDurationMinutes),
            windowStartUtc = onBreak
                ? (string?)null
                : now.AddSeconds(-Math.Clamp(
                    _config.UsageDurationMinutes * 60.0 - remainingSec,
                    0, _config.UsageDurationMinutes * 60.0)).ToString("o"),
            serviceHealth = IsHealthy ? "ok" : "degraded"
        };

        try
        {
            using var response = await _http.PostAsJsonAsync(
                _config.HaStatusWebhookUrl, payload, JsonOptions, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"HA returned {(int)response.StatusCode}");
            }

            _failures = 0;
            _nextAllowedUtc = DateTime.MinValue;
            _lastError = null;
            _logger?.LogInformation("HA status sent: {Event}", eventName);
            return true;
        }
        catch (Exception ex)
        {
            _failures++;
            _lastError = ex.Message;
            // 30 s, 1 min, 2 min, 4 min, 8 min cap.
            var backoff = TimeSpan.FromSeconds(Math.Min(480, 30 * (1 << Math.Min(_failures - 1, 4))));
            _nextAllowedUtc = DateTime.UtcNow.Add(backoff);
            // Never log the URL - it is the webhook's bearer secret.
            _logger?.LogWarning("HA status send failed ({Event}): {Reason}; next attempt in {Backoff}s",
                eventName, ex.Message, (int)backoff.TotalSeconds);
            return false;
        }
    }

    public void Dispose() => _http.Dispose();
}
