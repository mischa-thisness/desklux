using System.Text;
using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>
/// Config push against spec/contracts/peer-config-push.json: only the calibration keys leave the
/// machine, never tokens, agent guardrails or peers, and the peer command merges instead of replacing.
/// </summary>
public sealed class ConfigPushTests
{
    private static readonly JsonObject Contract = Repo.ReadJson("spec", "contracts", "peer-config-push.json");

    private const string OwnerToken = "placeholder-owner-token-0123456789abcdef";
    private const string NamedToken = "placeholder-named-token-0123456789abcdef";

    private static DeskLuxConfig LoadSample() => TempConfig.LoadMerged(new JsonObject
    {
        ["agentRemoteToken"] = OwnerToken,
        ["agentTokens"] = new JsonArray(new JsonObject { ["label"] = "ha", ["token"] = NamedToken, ["scopes"] = new JsonArray("read") }),
        ["agentAllowLock"] = true,
        ["sonosIp"] = "192.0.2.10",
        ["peers"] = new JsonArray(new JsonObject { ["name"] = "mac", ["os"] = "macos", ["url"] = "https://mac.example.ts.net:8443", ["enabled"] = true }),
        ["presets"] = new JsonObject { ["evening"] = 80.0 },
        ["unknownTopLevel"] = "stays-local"
    });

    [Fact]
    public void PushKeysMatchContract()
    {
        var expected = Contract["push_keys"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();
        Assert.Equal(expected, DeskLuxConfig.PeerPushKeys);
    }

    [Fact]
    public void PushPayloadHoldsOnlyCalibration()
    {
        var cfg = LoadSample();
        string json = cfg.ToPeerPushJson();
        var payload = JsonNode.Parse(json)!.AsObject();

        Assert.Equal(DeskLuxConfig.PeerPushKeys.OrderBy(k => k), payload.Select(kv => kv.Key).OrderBy(k => k));
        foreach (var key in Contract["never_pushed"]!.AsArray())
            Assert.False(payload.ContainsKey(key!.GetValue<string>()), $"{key} must not be pushed");
        Assert.DoesNotContain(OwnerToken, json);
        Assert.DoesNotContain(NamedToken, json);
        Assert.DoesNotContain("unknownTopLevel", json);
        Assert.Equal(80.0, payload["presets"]!["evening"]!.GetValue<double>());
        Assert.NotNull(payload["displays"]!["swift"]!["sdrCurve"]);
    }

    [Fact]
    public void MacCommandMergesPayloadAndCarriesNoSecrets()
    {
        var cfg = LoadSample();
        string cmd = PeerMacBridge.BuildConfigPushCommand(cfg.ToPeerPushJson());

        PeerShellCommand.Validate(cmd);
        Assert.StartsWith("umask 077 && ", cmd);
        Assert.DoesNotContain(OwnerToken, cmd);
        Assert.DoesNotContain(NamedToken, cmd);
        string b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(cfg.ToJson()));
        Assert.DoesNotContain(b64, cmd);
        // Merge on the peer (osascript JXA), not a file replace; SYNCED only when osascript succeeds.
        Assert.Contains("/usr/bin/osascript -l JavaScript -e '", cmd);
        Assert.Contains("var K=[\"displays\",\"presets\",\"nitsSteps\"]", cmd);
        Assert.DoesNotContain(" mv ", cmd);
        Assert.DoesNotContain("base64 -d", cmd);
        Assert.EndsWith(" ~/.config/desk-brightness/config.json " + PeerShellCommand.Arg(Convert.ToBase64String(Encoding.UTF8.GetBytes(cfg.ToPeerPushJson()))) + " >/dev/null && echo SYNCED", cmd);
    }
}
