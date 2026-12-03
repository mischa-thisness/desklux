using System.Text;
using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>
/// Calls the embedded server's router directly (no listener is started, so port 18432 is never
/// bound) with DESKLUX_CONFIG_PATH on a throwaway file. Only config-backed routes are exercised;
/// none of them touch displays or the peer.
/// </summary>
public sealed class AgentServerTests : IDisposable
{
    private readonly TempConfig _tmp = new();
    private readonly DeskLuxAgentServer _server;

    public AgentServerTests()
    {
        _server = new DeskLuxAgentServer(new DeskLuxCoordinator());
    }

    public void Dispose()
    {
        _server.Dispose();
        _tmp.Dispose();
    }

    private async Task<(int Status, JsonNode? Body)> Send(string method, string route, object? body = null)
    {
        byte[] payload = body == null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(JsonSerializerShim.Serialize(body));
        var (status, _, respBody, _) = await _server.HandleHttpAsync(method, route, "", payload, new Dictionary<string, string>());
        return (status, respBody.Length == 0 ? null : JsonNode.Parse(respBody));
    }

    [Fact]
    public async Task OpenApiAndManifestAreServed()
    {
        var (s1, oa) = await Send("GET", "openapi.json");
        Assert.Equal(200, s1);
        Assert.Equal("3.1.0", oa!["openapi"]!.GetValue<string>());

        var (s2, mf) = await Send("GET", ".well-known/agent.json");
        Assert.Equal(200, s2);
        Assert.NotNull(mf);
    }

    [Fact]
    public async Task McpToolsListHasTenTools()
    {
        var (status, resp) = await Send("POST", "mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        Assert.Equal(200, status);
        Assert.Equal(10, resp!["result"]!["tools"]!.AsArray().Count);
    }

    [Fact]
    public async Task ConfigRouteRedactsToken()
    {
        var cfg = DeskLuxConfig.Load();
        cfg.AgentRemoteToken = "test-secret-token-xyz";
        Assert.True(cfg.Save());

        var (status, body) = await Send("GET", "api/v1/config");
        Assert.Equal(200, status);
        string text = body!.ToJsonString();
        Assert.DoesNotContain("test-secret-token-xyz", text);
    }

    [Fact]
    public async Task PresetSaveListDelete()
    {
        var (s1, saved) = await Send("POST", "api/v1/preset", new { action = "save", preset = "coding", nits = 195 });
        Assert.Equal(200, s1);
        Assert.Equal(195, saved!["nits"]!.GetValue<double>());
        Assert.Equal(195, DeskLuxConfig.Load().Presets["coding"]);

        var (s2, _) = await Send("POST", "api/v1/preset", new { action = "delete", preset = "coding" });
        Assert.Equal(200, s2);
        Assert.False(DeskLuxConfig.Load().Presets.ContainsKey("coding"));
    }

    [Fact]
    public async Task ScheduleSetAndGet()
    {
        var entries = new[] { new { time = "08:00", nits = 220 }, new { time = "21:00", nits = 95 } };
        var (s1, set) = await Send("POST", "api/v1/schedule", new { action = "set", enabled = true, mode = "circadian", entries });
        Assert.Equal(200, s1);
        Assert.Equal("circadian", set!["schedule"]!["mode"]!.GetValue<string>());

        var (s2, bad) = await Send("POST", "api/v1/schedule", new { action = "set", entries = new[] { new { time = "8am", nits = 100 } } });
        Assert.Equal(400, s2);
        Assert.Equal("invalid_time_format", bad!["error"]!.GetValue<string>());

        var (s3, got) = await Send("POST", "api/v1/schedule", new { action = "get" });
        Assert.Equal(200, s3);
        Assert.Equal(2, got!["schedule"]!["entries"]!.AsArray().Count);
    }

    [Fact]
    public async Task PeersRejectClearTextUrlAndAcceptHttps()
    {
        var (s1, rej) = await Send("POST", "api/v1/peers", new { action = "upsert", name = "studio-mac", url = "http://studio-mac.example.ts.net:8443" });
        Assert.Equal(400, s1);
        Assert.Equal("invalid_url_scheme", rej!["error"]!.GetValue<string>());

        _server.ConfirmHandler = (_, _) => Task.FromResult(true); // the user approves the peer changes
        var (s2, ok) = await Send("POST", "api/v1/peers", new { action = "upsert", name = "studio-mac", os = "macos", url = "https://studio-mac.example.ts.net:8443" });
        Assert.Equal(200, s2);
        Assert.False(ok!["mesh_token_trusted"]!.GetValue<bool>());

        var (s3, rm) = await Send("POST", "api/v1/peers", new { action = "remove", name = "studio-mac" });
        Assert.Equal(200, s3);
        Assert.Equal(1, rm!["removed"]!.GetValue<int>());
    }

    [Fact]
    public async Task ConfigToolUpdatesSettings()
    {
        var (status, body) = await Send("POST", "api/v1/config", new { action = "set", updates = new { lock_to_swift_max = true } });
        Assert.Equal(200, status);
        Assert.True(DeskLuxConfig.Load().LockToSwiftMax, body?.ToJsonString());
    }

    [Fact]
    public async Task KillSwitchReturns503()
    {
        var cfg = DeskLuxConfig.Load();
        cfg.AgentMcpEnabled = false;
        Assert.True(cfg.Save());
        var (status, _) = await Send("POST", "mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" });
        Assert.Equal(503, status);
    }
}

internal static class JsonSerializerShim
{
    public static string Serialize(object value) => System.Text.Json.JsonSerializer.Serialize(value);
}
