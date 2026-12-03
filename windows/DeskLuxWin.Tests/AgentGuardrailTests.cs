using System.Text;
using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>
/// The agent API must not be able to widen its own limits: agent* keys are read-only, force needs the
/// hand-set agentAllowForce, curves move in small steps and dry runs stop at the power gates.
/// Only paths that are refused before any display, helper or peer call are exercised here.
/// </summary>
public sealed class AgentGuardrailTests : IDisposable
{
    private readonly TempConfig _tmp = new();
    private readonly DeskLuxAgentServer _server;

    public AgentGuardrailTests()
    {
        _server = new DeskLuxAgentServer(new DeskLuxCoordinator());
    }

    public void Dispose()
    {
        _server.Dispose();
        _tmp.Dispose();
    }

    private async Task<(int Status, JsonNode? Body)> SendRaw(string route, string json)
    {
        var (status, _, respBody, _) = await _server.HandleHttpAsync("POST", route, "", Encoding.UTF8.GetBytes(json), new Dictionary<string, string>());
        return (status, respBody.Length == 0 ? null : JsonNode.Parse(respBody));
    }

    private static void Configure(Action<DeskLuxConfig> change)
    {
        var cfg = DeskLuxConfig.Load();
        change(cfg);
        Assert.True(cfg.Save());
    }

    [Theory]
    [InlineData("{\"agent_allow_lock\":true}")]
    [InlineData("{\"agent_allow_display_power\":true}")]
    [InlineData("{\"agent_min_nits\":15,\"agent_max_nits\":500}")]
    [InlineData("{\"agent_allow_force\":true}")]
    [InlineData("{\"agent_mcp_port\":18555}")]
    [InlineData("{\"agentAllowLock\":true}")]
    [InlineData("{\"sync_peer\":false,\"agent_max_nits\":500}")]
    public async Task ConfigSetRejectsGuardrailKeys(string updates)
    {
        Configure(c => c.AgentMaxNits = 300);
        var (status, body) = await SendRaw("api/v1/config", "{\"action\":\"set\",\"updates\":" + updates + "}");
        Assert.Equal(400, status);
        Assert.Equal("guardrail_not_agent_settable", body!["error"]!.GetValue<string>());
        var after = DeskLuxConfig.Load();
        Assert.Equal(300, after.AgentMaxNits);
        Assert.False(after.AgentAllowLock);
        Assert.False(after.AgentAllowForce);
        Assert.True(after.SyncPeer);
        Assert.Equal(18432, after.AgentMcpPort);
    }

    [Theory]
    [InlineData("api/v1/brightness", "{\"action\":\"set_nits\",\"nits\":450,\"force\":true}")]
    [InlineData("api/v1/brightness", "{\"action\":\"ramp\",\"nits\":450,\"force\":true}")]
    [InlineData("api/v1/preset", "{\"action\":\"apply\",\"preset\":\"custom\",\"nits\":450,\"force\":true}")]
    public async Task ForceIsIgnoredWithoutAllowForce(string route, string json)
    {
        Configure(c => { c.AgentMinNits = 40; c.AgentMaxNits = 300; });
        var (status, body) = await SendRaw(route, json);
        Assert.Equal(400, status);
        Assert.Equal("nits_out_of_agent_bounds", body!["error"]!.GetValue<string>());
        Assert.True(body["force_ignored"]!.GetValue<bool>());
    }

    [Fact]
    public void AllowForceMustBeABoolean()
    {
        using var bad = new TempConfig("{\"agentAllowForce\":\"true\"}");
        var cfg = DeskLuxConfig.Load();
        Assert.NotNull(cfg.LoadError);
        Assert.False(cfg.AgentAllowForce);
    }

    [Fact]
    public async Task CurveRewriteCannotJumpOrBreakMonotonicity()
    {
        var (s1, jump) = await SendRaw("api/v1/calibration", "{\"action\":\"set_curve\",\"display\":\"legion\",\"curve\":[[15,100],[500,100]]}");
        Assert.Equal(400, s1);
        Assert.Equal("curve_deviation_too_large", jump!["error"]!.GetValue<string>());

        var (s2, down) = await SendRaw("api/v1/calibration", "{\"action\":\"set_curve\",\"display\":\"legion\",\"curve\":[[15,30],[200,20],[500,90]]}");
        Assert.Equal(400, s2);
        Assert.Equal("curve_not_monotonic", down!["error"]!.GetValue<string>());

        var (s3, anchor) = await SendRaw("api/v1/calibration", "{\"action\":\"upsert_anchor\",\"display\":\"swift\",\"reference_nits\":60,\"swift_sdr_percent\":100}");
        Assert.Equal(400, s3);
        Assert.Equal("curve_deviation_too_large", anchor!["error"]!.GetValue<string>());

        Assert.Equal(new DeskLuxConfig().Displays.Legion.WmiCurve.Select(p => p[1]), DeskLuxConfig.Load().Displays.Legion.WmiCurve.Select(p => p[1]));
    }

    [Fact]
    public void CurveWalkStopsAtRawCeiling()
    {
        var factory = new DeskLuxConfig().Displays.Swift.SdrCurve;
        List<double[]> Shift(double by) => factory.Select(p => new[] { p[0], Math.Min(100.0, p[1] + by) }).ToList();

        Assert.Null(DeskLuxAgentServer.ValidateAgentCurve(Shift(24), factory, factory, 100, allowForce: false));
        var walked = DeskLuxAgentServer.ValidateAgentCurve(Shift(48), Shift(24), factory, 100, allowForce: false);
        Assert.NotNull(walked);
        Assert.Contains("curve_exceeds_raw_ceiling", System.Text.Json.JsonSerializer.Serialize(walked));
        Assert.Null(DeskLuxAgentServer.ValidateAgentCurve(Shift(48), Shift(24), factory, 100, allowForce: true));
    }

    [Fact]
    public async Task DryRunHonoursPowerAndLockGates()
    {
        Configure(c => c.AgentAllowDisplayPower = false);
        var (s1, power) = await SendRaw("api/v1/power", "{\"action\":\"displays_off_awake\",\"dry_run\":true}");
        Assert.Equal(400, s1);
        Assert.Equal("display_power_disabled_by_config", power!["error"]!.GetValue<string>());

        Configure(c => c.AgentAllowDisplayPower = true);
        var (s2, lockErr) = await SendRaw("api/v1/power", "{\"action\":\"desk_off\",\"lock\":true,\"dry_run\":true}");
        Assert.Equal(400, s2);
        Assert.Equal("workstation_lock_disabled_by_config", lockErr!["error"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("api/v1/brightness", "{\"action\":\"set_nits\",\"nits\":\"NaN\"}", "nits")]
    [InlineData("api/v1/brightness", "{\"action\":\"set_nits\",\"nits\":\"200\"}", "nits")]
    [InlineData("api/v1/brightness", "{\"action\":\"set_nits\",\"nits\":true}", "nits")]
    [InlineData("api/v1/brightness", "{\"action\":\"ramp\",\"nits\":200,\"duration_ms\":1e400}", "duration_ms")]
    [InlineData("api/v1/power", "{\"action\":\"status\",\"delay_ms\":\"1e300\"}", "delay_ms")]
    [InlineData("api/v1/calibration", "{\"action\":\"set_curve\",\"display\":\"legion\",\"curve\":[[15,5],[500,\"nan\"]]}", "curve[1][1]")]
    [InlineData("api/v1/schedule", "{\"action\":\"set\",\"entries\":[{\"time\":\"08:00\",\"nits\":\"Infinity\"}]}", "entries[0].nits")]
    [InlineData("api/v1/preset", "{\"action\":\"save\",\"preset\":\"x\",\"nits\":[200]}", "nits")]
    public async Task NonFiniteOrNonNumericNumbersAreRejected(string route, string json, string field)
    {
        string before = DeskLuxConfig.Load().ToJson();
        var (status, body) = await SendRaw(route, json);
        Assert.Equal(400, status);
        Assert.Equal("invalid_number", body!["error"]!.GetValue<string>());
        Assert.Equal(field, body["field"]!.GetValue<string>());
        Assert.Equal(before, DeskLuxConfig.Load().ToJson());
    }

    [Fact]
    public void FiniteNumbersPassValidation()
    {
        var args = JsonNode.Parse("{\"nits\":200,\"delay_ms\":1e300,\"delta\":-3,\"curve\":[[15,5.5],[500,100]],\"entries\":[{\"time\":\"08:00\",\"nits\":120}]}")!.AsObject();
        Assert.Null(DeskLuxAgentServer.FirstInvalidNumber(args));
    }
}
