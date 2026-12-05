using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using ScreenTimeGuardian.Shared;

namespace ScreenTimeGuardian.Service;

/// <summary>
/// Outbound-only command pull for Home Assistant (PLAN.md T2a phase 2b).
/// Polls a per-child input_text helper for a one-shot command
/// {action, childKey, nonce, issuedUtc, expiresUtc, operator}, validates it,
/// applies it through the existing IPC queue and clears the helper.
///
/// Trust notes: the per-child helper entity IS the sync binding (STG only ever
/// reads its own child's entity and re-checks childKey), so no syncId is needed
/// in the payload. HA templates cannot compute HMAC, so authenticity rests on
/// the HA token used to read + only parent-pressed buttons writing the helper;
/// nonce + expiry provide replay protection. Consumed nonces are persisted in
/// commands.json (separate from state.json, which TimerManager rewrites whole).
/// </summary>
public sealed class HaCommandClient : IDisposable
{
    public const string ActionLock = "lock";
    public const string ActionUnlock = "unlock";
    public const string ActionBonus = "bonus";
    public const string ActionSuspend = "suspend";
    public const string ActionResume = "resume";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ILogger? _logger;
    private readonly HttpClient _http;
    // (ipcCommand, payload): payload carries bonus minutes for STG_BONUS.
    private readonly Action<string, string?> _apply;
    private readonly string _noncePath;
    private readonly HashSet<string> _consumed = new();
    private readonly Dictionary<string, DateTimeOffset> _nonceSeen = new();
    private readonly object _nonceGate = new();

    private AppConfig _config;
    private DateTime _nextAllowedUtc = DateTime.MinValue;
    private int _failures;
    private string? _lastError;
    private bool _noncesLoaded;

    public HaCommandClient(ILogger? logger, AppConfig config, Action<string, string?> apply,
        string? baseDir = null, HttpMessageHandler? handler = null)
    {
        _logger = logger;
        _config = config;
        _apply = apply;
        _http = new HttpClient(handler ?? new HttpClientHandler())
        {
            Timeout = TimeSpan.FromSeconds(5)
        };
        var dir = baseDir ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ScreenTimeGuardian");
        _noncePath = Path.Combine(dir, "commands.json");
    }

    public void UpdateConfig(AppConfig config) => _config = config;

    /// <summary>True when the next poll is not throttled by backoff.</summary>
    public bool CanPoll => DateTime.UtcNow >= _nextAllowedUtc;

    public string? LastError => _lastError;

    /// <summary>Poll interval from config, clamped to 5-300 s (no-spam bound).</summary>
    public int PollSeconds => Math.Clamp(_config.CommandPollSeconds, 5, 300);

    /// <summary>
    /// One poll cycle. Returns true when a command was applied. Never throws;
    /// failures back off exponentially (30 s → 8 min cap), auth failures pause
    /// for 8 min. The loop task owns the delay between calls.
    /// </summary>
    public async Task<bool> PollOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.HaCommandsEnabled || !CanPoll)
        {
            return false;
        }

        var child = _config.ChildKey.Trim().ToLowerInvariant();
        var origin = new Uri(_config.HaStatusWebhookUrl).GetLeftPart(UriPartial.Authority);
        var entity = $"input_text.stg_{child}_command";

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{origin}/api/states/{entity}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.HaToken);
            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // Never retry tightly on bad credentials - wait for a config fix.
                Fail("HA rejected the token (401/403) - update the HA token in Config",
                    TimeSpan.FromMinutes(8));
                return false;
            }
            if (!response.IsSuccessStatusCode)
            {
                Fail($"HA command poll returned {(int)response.StatusCode}", NextBackoff());
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var state = doc.RootElement.TryGetProperty("state", out var stateEl)
                ? stateEl.GetString() ?? ""
                : "";

            if (string.IsNullOrWhiteSpace(state) || state is "unknown" or "unavailable")
            {
                Succeed(); // transport healthy, no pending command
                return false;
            }

            return await HandleCommandStateAsync(state, origin, entity, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            Fail(ex.Message, NextBackoff());
            return false;
        }
    }

    private async Task<bool> HandleCommandStateAsync(
        string state, string origin, string entity, CancellationToken ct)
    {
        string action, childKey, nonce, @operator;
        DateTimeOffset issued, expires;
        int minutes = 0;
        try
        {
            using var cmd = JsonDocument.Parse(state);
            var root = cmd.RootElement;
            action = root.GetProperty("action").GetString() ?? "";
            childKey = (root.GetProperty("childKey").GetString() ?? "").Trim().ToLowerInvariant();
            nonce = root.GetProperty("nonce").GetString() ?? "";
            @operator = root.TryGetProperty("operator", out var op) ? op.GetString() ?? "unknown" : "unknown";
            issued = DateTimeOffset.Parse(root.GetProperty("issuedUtc").GetString() ?? "");
            expires = DateTimeOffset.Parse(root.GetProperty("expiresUtc").GetString() ?? "");
            minutes = root.TryGetProperty("minutes", out var mEl) && mEl.TryGetInt32(out var mv) ? mv : 0;
        }
        catch (Exception ex)
        {
            // Malformed command: clear it so it cannot fire later, but the
            // transport itself is healthy.
            _logger?.LogError("Ignoring malformed HA command: {Reason}", ex.Message);
            await ClearHelperAsync(origin, entity, ct);
            Succeed();
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        var problems = new List<string>();
        if (action is not (ActionLock or ActionUnlock or ActionBonus or ActionSuspend or ActionResume))
            problems.Add($"unknown action '{action}'");
        if (!string.Equals(childKey, _config.ChildKey.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            problems.Add($"childKey '{childKey}' does not match this PC");
        if (string.IsNullOrWhiteSpace(nonce)) problems.Add("missing nonce");
        if (expires <= now) problems.Add("expired");
        if (issued > now.AddMinutes(10)) problems.Add("issued in the future (clock skew)");

        if (problems.Count > 0)
        {
            _logger?.LogWarning("Rejected HA command ({Reason}); clearing helper", string.Join("; ", problems));
            await ClearHelperAsync(origin, entity, ct);
            Succeed();
            return false;
        }

        lock (_nonceGate)
        {
            LoadNoncesLocked();
            if (_consumed.Contains(nonce))
            {
                // Already applied (clear failed earlier): just retry the clear.
                _ = ClearHelperAsync(origin, entity, ct);
                return false;
            }
        }

        // Apply BEFORE consuming/clearing: if the IPC write fails the command
        // stays pending and is retried; if clear fails the nonce blocks replay.
        string ipcCommand;
        string? payload = null;
        switch (action)
        {
            case ActionLock:
                ipcCommand = IpcMessages.LOCK_SCREEN_CMD;
                break;
            case ActionUnlock:
                ipcCommand = IpcMessages.UNLOCK_SCREEN_CMD;
                break;
            case ActionBonus:
                ipcCommand = IpcMessages.BONUS_CMD;
                payload = (minutes >= 1 && minutes <= 240 ? minutes : 15).ToString();
                break;
            case ActionSuspend:
                ipcCommand = IpcMessages.SUSPEND_CMD;
                break;
            case ActionResume:
                ipcCommand = IpcMessages.RESUME_CMD;
                break;
            default:
                // Unreachable: the action whitelist above already rejected it.
                await ClearHelperAsync(origin, entity, ct);
                Succeed();
                return false;
        }
        _apply(ipcCommand, payload);

        lock (_nonceGate)
        {
            LoadNoncesLocked();
            _consumed.Add(nonce);
            _nonceSeen[nonce] = DateTimeOffset.UtcNow;
            PersistNoncesLocked();
        }

        await ClearHelperAsync(origin, entity, ct);
        Succeed();
        // Audit: operator + nonce in the service log (never the token/URL).
        _logger?.LogInformation("HA command applied: {Action} (operator={Operator}, nonce={Nonce})",
            action, @operator, nonce);
        return true;
    }

    private async Task ClearHelperAsync(string origin, string entity, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"{origin}/api/services/input_text/set_value");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.HaToken);
            request.Content = JsonContent.Create(new { entity_id = entity, value = "" }, options: JsonOptions);
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger?.LogWarning("HA helper clear returned {Status}; nonce store prevents replay",
                    (int)response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            // Non-fatal: the consumed nonce prevents re-application either way.
            _logger?.LogWarning("HA helper clear failed: {Reason}", ex.Message);
        }
    }

    private TimeSpan NextBackoff() =>
        TimeSpan.FromSeconds(Math.Min(480, 30 * (1 << Math.Min(_failures - 1, 4))));

    private void Fail(string reason, TimeSpan delay)
    {
        _failures++;
        _lastError = reason;
        _nextAllowedUtc = DateTime.UtcNow.Add(delay);
        _logger?.LogWarning("HA command poll failed: {Reason}; next attempt in {Backoff}s",
            reason, (int)delay.TotalSeconds);
    }

    private void Succeed()
    {
        _failures = 0;
        _lastError = null;
        _nextAllowedUtc = DateTime.MinValue;
    }

    private void LoadNoncesLocked()
    {
        if (_noncesLoaded) return;
        _noncesLoaded = true;
        try
        {
            if (!File.Exists(_noncePath)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_noncePath));
            foreach (var item in doc.RootElement.GetProperty("nonces").EnumerateArray())
            {
                var n = item.GetProperty("n").GetString() ?? "";
                var at = DateTimeOffset.Parse(item.GetProperty("at").GetString() ?? "");
                if (n.Length > 0 && at > DateTimeOffset.UtcNow.AddHours(-24))
                {
                    _consumed.Add(n);
                    _nonceSeen[n] = at;
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Could not load consumed nonces ({Reason}); continuing empty", ex.Message);
        }
    }

    private void PersistNoncesLocked()
    {
        try
        {
            // Prune entries older than 24 h and cap the file at 200 nonces.
            var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
            foreach (var stale in _nonceSeen.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
            {
                _nonceSeen.Remove(stale);
                _consumed.Remove(stale);
            }
            while (_nonceSeen.Count > 200)
            {
                var oldest = _nonceSeen.OrderBy(kv => kv.Value).First().Key;
                _nonceSeen.Remove(oldest);
                _consumed.Remove(oldest);
            }

            var payload = new
            {
                nonces = _nonceSeen
                    .OrderByDescending(kv => kv.Value)
                    .Select(kv => new { n = kv.Key, at = kv.Value.ToString("o") })
                    .ToList()
            };
            var tmp = _noncePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload, JsonOptions));
            if (File.Exists(_noncePath)) File.Replace(_noncePath, _noncePath + ".bak", null);
            else File.Move(tmp, _noncePath);
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Could not persist consumed nonces: {Reason}", ex.Message);
        }
    }

    public void Dispose() => _http.Dispose();
}
