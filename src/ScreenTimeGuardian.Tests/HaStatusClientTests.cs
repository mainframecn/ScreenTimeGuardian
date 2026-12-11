using System.Net;
using System.Net.Http.Json;
using ScreenTimeGuardian.Service;
using ScreenTimeGuardian.Shared;
using Xunit;

namespace ScreenTimeGuardian.Tests;

// HA status phase (PLAN.md T2a): payload shape, no-spam backoff, and disabled
// mode. Uses a fake HttpMessageHandler so no real HA is contacted.
public class HaStatusClientTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? LastBody { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Throw { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastBody = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            if (Throw) throw new HttpRequestException("offline");
            return new HttpResponseMessage(Status);
        }
    }

    private static AppConfig Config(string webhook = "http://ha.local:8123/api/webhook/test") => new()
    {
        SyncId = "abc123",
        ChildKey = "Weykhin",
        UsageDurationMinutes = 30,
        HaStatusWebhookUrl = webhook
    };

    [Fact]
    public async Task SendsExpectedStatusPayload()
    {
        var handler = new RecordingHandler();
        using var client = new HaStatusClient(null, Config(), handler);
        var end = new DateTime(2026, 12, 1, 14, 30, 0, DateTimeKind.Utc);

        var sent = await client.SendAsync("break_start", true, 899.4, end);

        Assert.True(sent);
        Assert.Equal(1, handler.Calls);
        Assert.NotNull(handler.LastBody);
        using var doc = System.Text.Json.JsonDocument.Parse(handler.LastBody!);
        var root = doc.RootElement;
        Assert.Equal("abc123", root.GetProperty("syncId").GetString());
        Assert.Equal("weykhin", root.GetProperty("childKey").GetString()); // normalised
        Assert.Equal("break_start", root.GetProperty("event").GetString());
        Assert.True(root.GetProperty("onBreak").GetBoolean());
        Assert.Equal(899.4, root.GetProperty("remainingSec").GetDouble());
        Assert.Equal(end.ToString("o"), root.GetProperty("breakEndUtc").GetString());
        Assert.Equal("ok", root.GetProperty("serviceHealth").GetString());
        Assert.True(root.TryGetProperty("machineLabel", out _));
        Assert.True(root.TryGetProperty("timestampUtc", out _));
        // On break there is no usage window running.
        Assert.Equal(30, root.GetProperty("usageMinutes").GetDouble());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, root.GetProperty("windowStartUtc").ValueKind);
    }

    [Fact]
    public async Task UsageWindowCarriesSharedPoolFields()
    {
        var handler = new RecordingHandler();
        using var client = new HaStatusClient(null, Config(), handler);

        var sent = await client.SendAsync("heartbeat", false, 899.4, null);

        Assert.True(sent);
        using var doc = System.Text.Json.JsonDocument.Parse(handler.LastBody!);
        var root = doc.RootElement;
        Assert.Equal(30, root.GetProperty("usageMinutes").GetDouble());
        // window start = timestamp - (window - remaining) = timestamp - 900.6 s
        var ts = DateTime.Parse(root.GetProperty("timestampUtc").GetString()!,
            null, System.Globalization.DateTimeStyles.RoundtripKind);
        var ws = DateTime.Parse(root.GetProperty("windowStartUtc").GetString()!,
            null, System.Globalization.DateTimeStyles.RoundtripKind);
        Assert.Equal(900.6, (ts - ws).TotalSeconds, precision: 1);
    }

    [Fact]
    public async Task FailureBackoffPreventsSpammingHa()
    {
        var handler = new RecordingHandler { Throw = true };
        using var client = new HaStatusClient(null, Config(), handler);

        Assert.False(await client.SendAsync("startup", false, 1800, null));
        Assert.False(client.CanSend); // backoff active: heartbeat slot must not be consumed
        Assert.False(await client.SendAsync("heartbeat", false, 1790, null)); // throttled
        Assert.False(await client.SendAsync("heartbeat", false, 1780, null)); // throttled
        Assert.Equal(1, handler.Calls);
        Assert.False(client.IsHealthy);
        Assert.NotNull(client.LastError);
    }

    [Fact]
    public async Task DisabledSyncNeverContactsHa()
    {
        var handler = new RecordingHandler();
        using var client = new HaStatusClient(null, Config(""), handler);

        Assert.False(await client.SendAsync("startup", false, 1800, null));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void IdentityIsGeneratedOnce()
    {
        var config = new AppConfig();
        config.EnsureIdentity();
        var first = config.SyncId;
        Assert.True(Guid.TryParseExact(first, "N", out _));
        config.EnsureIdentity();
        Assert.Equal(first, config.SyncId);
    }
}
