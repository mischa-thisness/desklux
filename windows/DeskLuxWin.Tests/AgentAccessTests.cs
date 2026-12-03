using System.IO;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>
/// Named scoped tokens, the audit log of mutating tool calls and the confirmation of peer changes and
/// config push. The router is called directly (no listener, port 18432 is never bound), with a
/// throwaway config.json (and so a throwaway agent-audit.jsonl); only config-backed tools run.
/// </summary>
public sealed class AgentAccessTests : IDisposable
{
    private const string Owner = "test-owner-token-0123456789abcdefghijkl";
    private const string Read = "test-read-token-0123456789abcdefghijklmn";
    private const string Bright = "test-bright-token-0123456789abcdefghijkl";

    private readonly TempConfig _tmp;
    private readonly DeskLuxAgentServer _server;
    private readonly string? _prevRequire = Environment.GetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN");
    private readonly string? _prevToken = Environment.GetEnvironmentVariable("DESKLUX_MCP_TOKEN");

    public AgentAccessTests()
    {
        Environment.SetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN", null);
        Environment.SetEnvironmentVariable("DESKLUX_MCP_TOKEN", null);
        var cfg = JsonNode.Parse(DeskLuxConfig.DefaultConfigJson())!.AsObject();
        cfg["agentRemoteToken"] = Owner;
        cfg["agentTokens"] = new JsonArray
        {
            new JsonObject { ["label"] = "dashboard", ["token"] = Read, ["scopes"] = new JsonArray("read") },
            new JsonObject { ["label"] = "lights", ["token"] = Bright, ["scopes"] = new JsonArray("brightness") },
            new JsonObject { ["label"] = "too-short", ["token"] = "test-short", ["scopes"] = new JsonArray("admin") },
            new JsonObject { ["label"] = "typo", ["token"] = "test-typo-token-0123456789abcdefghijklmn", ["scopes"] = new JsonArray("admn") },
        };
        _tmp = new TempConfig(cfg.ToJsonString());
        _server = new DeskLuxAgentServer(new DeskLuxCoordinator());
    }

    public void Dispose()
    {
        _server.Dispose();
        _tmp.Dispose();
        Environment.SetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN", _prevRequire);
        Environment.SetEnvironmentVariable("DESKLUX_MCP_TOKEN", _prevToken);
    }

    private static AgentCaller CallerFor(string token)
    {
        var (allowed, valid, label, scopes) = DeskLuxAgentServer.AuthorizeCaller(IPAddress.Loopback, token, true, DeskLuxConfig.Load());
        Assert.True(allowed && valid);
        return new AgentCaller("rest", "127.0.0.1", label, scopes);
    }

    private async Task<(int Status, JsonNode? Body)> Send(string route, string json, AgentCaller? caller = null)
    {
        var (status, _, body, _) = await _server.HandleHttpAsync("POST", route, "", Encoding.UTF8.GetBytes(json),
            new Dictionary<string, string>(), null, caller);
        return (status, body.Length == 0 ? null : JsonNode.Parse(body));
    }

    private static string Error(JsonNode? body) => body?["error"]?.GetValue<string>() ?? "";

    [Theory]
    [InlineData("desklux_status", "{}", "read")]
    [InlineData("desklux_diagnostics", "{\"check_peer\":true}", "read")]
    [InlineData("desklux_brightness", "{}", "read")]
    [InlineData("desklux_brightness", "{\"action\":\"set_nits\"}", "brightness")]
    [InlineData("desklux_preset", "{\"action\":\"list\"}", "read")]
    [InlineData("desklux_preset", "{}", "brightness")]
    [InlineData("desklux_display_power", "{}", "read")]
    [InlineData("desklux_display_power", "{\"action\":\"desk_off\"}", "power")]
    [InlineData("desklux_calibration", "{\"action\":\"set_trim\"}", "admin")]
    [InlineData("desklux_peers", "{\"action\":\"ping\"}", "read")]
    [InlineData("desklux_peers", "{\"action\":\"upsert\"}", "admin")]
    [InlineData("desklux_sync", "{}", "brightness")]
    [InlineData("desklux_sync", "{\"action\":\"push_config\"}", "admin")]
    [InlineData("desklux_schedule", "{\"action\":\"SET\"}", "brightness")]
    [InlineData("desklux_config", "{\"action\":\"set\"}", "admin")]
    [InlineData("desklux_unknown", "{\"action\":\"get\"}", "admin")]
    public void ScopeTableMatchesThePythonServer(string tool, string args, string scope)
    {
        Assert.Equal(scope, AgentAccess.ClassifyToolCall(tool, JsonNode.Parse(args)!.AsObject()).Scope);
    }

    [Fact]
    public void TokensResolveToLabelsAndMalformedEntriesAreIgnored()
    {
        var cfg = DeskLuxConfig.Load();
        Assert.Equal(new[] { "dashboard", "lights" }, AgentAccess.NamedTokens(cfg).Select(t => t.Label).ToArray());
        Assert.Equal("default", AgentAccess.MatchToken(Owner, cfg)!.Value.Label);
        Assert.Equal("dashboard", AgentAccess.MatchToken(Read, cfg)!.Value.Label);
        Assert.Null(AgentAccess.MatchToken("test-short", cfg));
        Assert.Null(AgentAccess.MatchToken("test-typo-token-0123456789abcdefghijklmn", cfg));
        Assert.Equal((true, true), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, Bright, true, cfg));
        Assert.Equal((false, false), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, "test-short", true, cfg));
    }

    [Fact]
    public void SanitizedConfigKeepsLabelsAndRedactsTokens()
    {
        string json = DeskLuxConfig.Load().ToSanitizedJson();
        Assert.DoesNotContain(Read, json);
        Assert.DoesNotContain(Owner, json);
        var tokens = JsonNode.Parse(json)!["agentTokens"]!.AsArray();
        Assert.Equal("dashboard", tokens[0]!["label"]!.GetValue<string>());
        Assert.Equal("***REDACTED***", tokens[0]!["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task ReadTokenCannotWriteAndEveryWriteIsAudited()
    {
        const string schedule = "{\"action\":\"set\",\"enabled\":false,\"entries\":[{\"time\":\"08:00\",\"nits\":220}]}";
        var (s1, denied) = await Send("api/v1/schedule", schedule, CallerFor(Read));
        Assert.Equal(400, s1);
        Assert.Equal("insufficient_scope", Error(denied));
        Assert.Equal("brightness", denied!["required_scope"]!.GetValue<string>());

        var (s2, _) = await Send("api/v1/schedule", schedule, CallerFor(Bright));
        Assert.Equal(200, s2);

        var (s3, cfgErr) = await Send("api/v1/config", "{\"action\":\"set\",\"updates\":{\"lock_to_swift_max\":true}}", CallerFor(Bright));
        Assert.Equal(400, s3);
        Assert.Equal("admin", cfgErr!["required_scope"]!.GetValue<string>());

        var (s4, _) = await Send("api/v1/schedule", "{\"action\":\"get\"}", CallerFor(Read));
        Assert.Equal(200, s4);

        var entries = AgentAccess.ReadAuditEntries(10);
        Assert.Equal(3, entries.Count);
        Assert.Equal(new[] { "dashboard:denied", "lights:ok", "lights:denied" },
            entries.Select(e => $"{e["token"]}:{e["outcome"]}").ToArray());
        var first = entries[0];
        Assert.Equal(1, first["v"]!.GetValue<int>());
        Assert.Equal("windows", first["app"]!.GetValue<string>());
        Assert.Equal("rest", first["transport"]!.GetValue<string>());
        Assert.Equal("127.0.0.1", first["client"]!.GetValue<string>());
        Assert.Equal("desklux_schedule", first["tool"]!.GetValue<string>());
        Assert.Equal("set", first["action"]!.GetValue<string>());
        Assert.Equal("insufficient_scope", first["error"]!.GetValue<string>());
        Assert.EndsWith("Z", first["ts"]!.GetValue<string>());
        Assert.Contains("lights@127.0.0.1", AgentAccess.FormatAuditEntries(entries));
    }

    [Fact]
    public async Task AuditEntryCannotForgeLines()
    {
        string forged = "set\\n2026-01-01 00:00:00  default@127.0.0.1  peers upsert  ok\\n" + new string('x', 200);
        var (status, _) = await Send("api/v1/config", "{\"action\":\"" + forged + "\"}", CallerFor(Read));
        Assert.Equal(400, status);
        var entry = Assert.Single(AgentAccess.ReadAuditEntries(10));
        string action = entry["action"]!.GetValue<string>();
        Assert.StartsWith("set2026-01-01", action);
        Assert.True(action.Length <= 64);
        Assert.All(action, ch => Assert.InRange(ch, ' ', '~'));
        Assert.DoesNotContain("\n", AgentAccess.FormatAuditEntries(new[] { entry }).TrimEnd('\n'));
    }

    [Fact]
    public void AuditLogRotates()
    {
        long previous = AgentAccess.AuditLogMaxBytes;
        AgentAccess.AuditLogMaxBytes = 400;
        try
        {
            for (int i = 0; i < 6; i++)
                AgentAccess.AppendAuditEntry(new JsonObject { ["v"] = 1, ["ts"] = AgentAccess.AuditTimestamp(), ["n"] = i, ["pad"] = new string('x', 120) });
            Assert.True(File.Exists(AgentAccess.AuditLogPath + ".1"));
            Assert.True(new FileInfo(AgentAccess.AuditLogPath).Length <= 400);
            var newest = AgentAccess.ReadAuditEntries(3);
            Assert.Equal(new[] { 3, 4, 5 }, newest.Select(e => e["n"]!.GetValue<int>()).ToArray());
        }
        finally
        {
            AgentAccess.AuditLogMaxBytes = previous;
        }
    }

    private const string Upsert = "{\"action\":\"upsert\",\"name\":\"studio\",\"os\":\"macos\",\"url\":\"https://studio.example.ts.net:8443\"}";

    [Fact]
    public async Task PeerChangeWithoutWindowIsRefused()
    {
        var (status, body) = await Send("api/v1/peers", Upsert);
        Assert.Equal(400, status);
        Assert.Equal("confirmation_unavailable", Error(body));
        Assert.Empty(DeskLuxConfig.Load().Peers);
    }

    [Fact]
    public async Task ConfirmationNamesTheCallerAndHonoursTheAnswer()
    {
        AgentConfirmRequest? asked = null;
        _server.ConfirmHandler = (req, _) => { asked = req; return Task.FromResult(false); };
        var (s1, denied) = await Send("api/v1/peers", Upsert, CallerFor(Owner));
        Assert.Equal(400, s1);
        Assert.Equal("confirmation_denied", Error(denied));
        Assert.Empty(DeskLuxConfig.Load().Peers);
        Assert.NotNull(asked);
        Assert.Equal("peer_change", asked!.Reason);
        Assert.Equal("default", asked.Token);
        Assert.Equal("127.0.0.1", asked.Client);
        Assert.Equal("upsert", asked.Action);
        Assert.Contains("studio", asked.Message);

        _server.ConfirmHandler = (_, _) => Task.FromResult(true);
        var (s2, _) = await Send("api/v1/peers", Upsert, CallerFor(Owner));
        Assert.Equal(200, s2);
        Assert.Single(DeskLuxConfig.Load().Peers);
    }

    [Fact]
    public async Task CalibrationPushToPeerNeedsConfirmation()
    {
        // desklux_calibration push_to_peer (and the push_to_peer flag) copy the whole config, like push_config.
        var (s1, unavailable) = await Send("api/v1/calibration", "{\"action\":\"push_to_peer\"}");
        Assert.Equal(400, s1);
        Assert.Equal("confirmation_unavailable", Error(unavailable));

        var reasons = new List<string>();
        _server.ConfirmHandler = (req, _) => { reasons.Add(req.Reason); return Task.FromResult(false); };
        var (_, denied) = await Send("api/v1/calibration", "{\"action\":\"push_to_peer\"}");
        Assert.Equal("confirmation_denied", Error(denied));
        var (_, resetDenied) = await Send("api/v1/calibration", "{\"action\":\"reset\",\"display\":\"legion\",\"push_to_peer\":true}");
        Assert.Equal("confirmation_denied", Error(resetDenied));
        Assert.Equal(new[] { "config_push", "config_push" }, reasons);
    }

    [Fact]
    public async Task InvalidPeerInputIsRejectedBeforeAsking()
    {
        int asked = 0;
        _server.ConfirmHandler = (_, _) => { asked++; return Task.FromResult(true); };
        var (_, bad) = await Send("api/v1/peers", "{\"action\":\"upsert\",\"name\":\"studio\",\"url\":\"http://studio.example.ts.net\"}");
        Assert.Equal("invalid_url_scheme", Error(bad));
        var (_, missing) = await Send("api/v1/peers", "{\"action\":\"remove\",\"name\":\"nobody\"}");
        Assert.Equal(0, missing!["removed"]!.GetValue<int>());
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task UnansweredConfirmationTimesOutToDeny()
    {
        _server.ConfirmTimeout = TimeSpan.FromMilliseconds(200);
        bool cancelled = false;
        _server.ConfirmHandler = async (_, ct) =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
            catch (OperationCanceledException) { cancelled = true; }
            return true;
        };
        var (status, body) = await Send("api/v1/sync", "{\"action\":\"push_config\"}");
        Assert.Equal(400, status);
        Assert.Equal("confirmation_timeout", Error(body));
        Assert.Equal("config_push", body!["confirmation_required"]!.GetValue<string>());
        await Task.Delay(300);
        Assert.True(cancelled, "the prompt was not told to close");
    }

    [Fact]
    public async Task OptOutSkipsConfirmation()
    {
        var cfg = DeskLuxConfig.Load();
        cfg.AgentConfirmSensitive = false;
        Assert.True(cfg.Save());
        var (status, _) = await Send("api/v1/peers", Upsert);
        Assert.Equal(200, status);
    }

    [Fact]
    public void MistypedAgentTokensMakeTheConfigUnreadable()
    {
        using var bad = new TempConfig("{\"agentTokens\":\"admin\"}");
        Assert.NotNull(DeskLuxConfig.Load().LoadError);
    }
}
