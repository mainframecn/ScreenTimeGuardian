using System.Net;
using System.Text;
using ScreenTimeGuardian.Service;
using ScreenTimeGuardian.Shared;
using Xunit;

namespace ScreenTimeGuardian.Tests;

// HA command pull (PLAN.md T2a phase 2b): the client must apply exactly one
// valid command, reject replays/expiry/mismatched children, and never tight-
// loop on auth failures. Fake handler routes GET state / POST clear calls.
public class HaCommandClientTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "stg-cmdtests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class FakeHa : HttpMessageHandler
    {
        public string State = "";            // value of the command helper
        public int Gets { get; private set; }
        public int Clears { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get)
            {
                Gets++;
                if (Status != HttpStatusCode.OK)
                {
                    return new HttpResponseMessage(Status);
                }
                var body = $"{{\"state\":\"{State.Replace("\"", "\\\"")}\",\"attributes\":{{}}}}";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            Clears++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private static AppConfig Config(string child = "danai") => new()
    {
        SyncId = "abc",
        ChildKey = child,
        HaStatusWebhookUrl = "http://ha.local:8123/api/webhook/x",
        HaToken = "test-token",
        CommandPollSeconds = 15
    };

    private static string Command(string action = "lock", string child = "danai",
        string? nonce = null, DateTimeOffset? expires = null, DateTimeOffset? issued = null,
        int? minutes = null)
    {
        var now = DateTimeOffset.UtcNow;
        var dict = new Dictionary<string, object?>
        {
            ["action"] = action,
            ["childKey"] = child,
            ["nonce"] = nonce ?? Guid.NewGuid().ToString("N"),
            ["issuedUtc"] = (issued ?? now).ToString("o"),
            ["expiresUtc"] = (expires ?? now.AddMinutes(2)).ToString("o"),
            ["operator"] = "bas"
        };
        // Only present when set: the client reads it via TryGetProperty.
        if (minutes.HasValue) dict["minutes"] = minutes.Value;
        return System.Text.Json.JsonSerializer.Serialize(dict);
    }

    [Fact]
    public async Task ValidLockCommandIsAppliedAndHelperCleared()
    {
        var ha = new FakeHa { State = Command("lock") };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        var appliedNow = await client.PollOnceAsync();

        Assert.True(appliedNow);
        Assert.Equal([(IpcMessages.LOCK_SCREEN_CMD, (string?)null)], applied);
        Assert.Equal(1, ha.Clears); // helper emptied so it cannot re-fire
        Assert.True(client.CanPoll); // success resets backoff
    }

    [Fact]
    public async Task UnlockMapsToUnlockCommand()
    {
        var ha = new FakeHa { State = Command("unlock") };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.True(await client.PollOnceAsync());
        Assert.Equal([(IpcMessages.UNLOCK_SCREEN_CMD, (string?)null)], applied);
    }

    [Fact]
    public async Task ReplayedNonceIsNotAppliedTwice()
    {
        var nonce = Guid.NewGuid().ToString("N");
        var ha = new FakeHa { State = Command("lock", nonce: nonce) };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.True(await client.PollOnceAsync());
        // Simulate a failed clear: helper still holds the same command.
        var again = await client.PollOnceAsync();

        Assert.False(again);
        Assert.Single(applied); // nonce store blocked the replay
    }

    [Fact]
    public async Task ExpiredCommandIsRejectedAndCleared()
    {
        var ha = new FakeHa
        {
            State = Command("lock", expires: DateTimeOffset.UtcNow.AddMinutes(-1))
        };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.False(await client.PollOnceAsync());
        Assert.Empty(applied);
        Assert.Equal(1, ha.Clears); // stale command removed so it cannot fire later
    }

    [Fact]
    public async Task CommandForAnotherChildIsRejected()
    {
        var ha = new FakeHa { State = Command("lock", child: "weykhin") };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(child: "danai"), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.False(await client.PollOnceAsync());
        Assert.Empty(applied);
        Assert.Equal(1, ha.Clears);
    }

    [Fact]
    public async Task EmptyHelperIsANoOp()
    {
        var ha = new FakeHa { State = "" };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.False(await client.PollOnceAsync());
        Assert.Empty(applied);
        Assert.Equal(0, ha.Clears);
        Assert.True(client.CanPoll);
    }

    [Fact]
    public async Task AuthFailurePausesPollingInsteadOfRetrying()
    {
        var ha = new FakeHa { Status = HttpStatusCode.Unauthorized };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.False(await client.PollOnceAsync());
        Assert.False(client.CanPoll); // 8 min pause - no tight retry loop
        Assert.False(await client.PollOnceAsync()); // throttled: no second GET
        Assert.Equal(1, ha.Gets);
        Assert.NotNull(client.LastError);
        Assert.Empty(applied);
    }

    [Fact]
    public async Task DisabledWithoutTokenNeverContactsHa()
    {
        var ha = new FakeHa { State = Command("lock") };
        var applied = new List<(string cmd, string? payload)>();
        var config = Config();
        config.HaToken = "";
        using var client = new HaCommandClient(null, config, (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.False(await client.PollOnceAsync());
        Assert.Equal(0, ha.Gets);
        Assert.Empty(applied);
    }

    [Fact]
    public async Task MalformedCommandIsClearedNotApplied()
    {
        var ha = new FakeHa { State = "not-json-at-all" };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.False(await client.PollOnceAsync());
        Assert.Empty(applied);
        Assert.Equal(1, ha.Clears);
        Assert.True(client.CanPoll); // transport was healthy
    }

    [Fact]
    public async Task BonusCommandCarriesMinutesPayload()
    {
        var ha = new FakeHa { State = Command("bonus", minutes: 30) };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.True(await client.PollOnceAsync());
        Assert.Equal([(IpcMessages.BONUS_CMD, "30")], applied);
    }

    [Fact]
    public async Task SuspendCommandMapsToSuspendCmd()
    {
        var ha = new FakeHa { State = Command("suspend") };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.True(await client.PollOnceAsync());
        Assert.Equal([(IpcMessages.SUSPEND_CMD, (string?)null)], applied);
    }

    [Fact]
    public async Task ResumeCommandMapsToResumeCmd()
    {
        var ha = new FakeHa { State = Command("resume") };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.True(await client.PollOnceAsync());
        Assert.Equal([(IpcMessages.RESUME_CMD, (string?)null)], applied);
    }

    [Fact]
    public async Task UnknownActionIsRejectedAndCleared()
    {
        var ha = new FakeHa { State = Command("reboot") };
        var applied = new List<(string cmd, string? payload)>();
        using var client = new HaCommandClient(null, Config(), (cmd, payload) => applied.Add((cmd, payload)), _dir, ha);

        Assert.False(await client.PollOnceAsync());
        Assert.Empty(applied);
        Assert.Equal(1, ha.Clears); // malformed-ish command removed, not left to fire later
    }
}
