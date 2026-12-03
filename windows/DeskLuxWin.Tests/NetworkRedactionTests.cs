using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>NetworkRedaction against spec/contracts/network-redaction.json (also asserted for Python by tests/test_network_redaction.py).</summary>
public sealed class NetworkRedactionTests
{
    private static readonly JsonObject Contract = Repo.ReadJson("spec", "contracts", "network-redaction.json");

    [Fact]
    public void PlaceholderAndAddressKeysMatchContract()
    {
        Assert.Equal(NetworkRedaction.Placeholder, Contract["placeholder"]!.GetValue<string>());
        var keys = Contract["address_keys"]!.AsArray().Select(k => k!.GetValue<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(keys.SetEquals(NetworkRedaction.AddressKeys));
    }

    [Fact]
    public void TextVectors()
    {
        foreach (var vec in Contract["text_vectors"]!.AsArray())
        {
            string input = vec!["input"]!.GetValue<string>();
            Assert.Equal(vec["redacted"]!.GetValue<string>(), NetworkRedaction.RedactText(input));
        }
    }

    [Fact]
    public void ObjectVectorsAndInputIsUnchanged()
    {
        foreach (var vec in Contract["object_vectors"]!.AsArray())
        {
            var input = vec!["input"]!;
            string before = input.ToJsonString();
            var got = NetworkRedaction.Redact(input);
            Assert.True(JsonNode.DeepEquals(vec["redacted"], got), $"{before} -> {got?.ToJsonString()}");
            Assert.Equal(before, input.ToJsonString());
        }
    }

    [Fact]
    public async Task AgentResponsesAreRedactedUnlessTheUserOptsIn()
    {
        const string PeerUrl = "https://studio-mac.example.ts.net:8443";
        using var tmp = new TempConfig();
        var cfg = DeskLuxConfig.Load();
        cfg.Peers = new List<PeerEntryConfig> { new() { Name = "studio-mac", Os = "macos", Url = PeerUrl, TailscaleIp = "100.64.0.10", Enabled = true } };
        cfg.SonosIp = "192.168.1.20";
        Assert.True(cfg.Save());
        using var server = new DeskLuxAgentServer(new DeskLuxCoordinator());

        async Task<string> Send(string method, string route, string body = "")
        {
            var (status, _, resp, _) = await server.HandleHttpAsync(method, route, "", System.Text.Encoding.UTF8.GetBytes(body), new Dictionary<string, string>());
            Assert.Equal(200, status);
            return System.Text.Encoding.UTF8.GetString(resp);
        }

        string config = await Send("GET", "api/v1/config");
        string peers = await Send("POST", "api/v1/peers", "{\"action\":\"list\"}");
        foreach (string body in new[] { config, peers })
        {
            Assert.DoesNotContain("studio-mac.example.ts.net", body);
            Assert.DoesNotContain("100.64.0.10", body);
            Assert.DoesNotContain("192.168.1.20", body);
            Assert.Contains("studio-mac", body);
        }

        cfg = DeskLuxConfig.Load();
        cfg.AgentShowNetworkDetails = true;
        Assert.True(cfg.Save());
        Assert.Contains(PeerUrl, await Send("POST", "api/v1/peers", "{\"action\":\"list\"}"));
    }

    [Fact]
    public void ShowNetworkDetailsDefaultsToFalse()
    {
        Assert.False(new DeskLuxConfig().AgentShowNetworkDetails);
        Assert.Contains("\"agentShowNetworkDetails\": false", DeskLuxConfig.DefaultConfigJson());
    }
}
