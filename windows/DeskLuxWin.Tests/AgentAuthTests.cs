using System.Net;
using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>
/// API token rules of the embedded server: required on loopback by default, explicit opt-out,
/// generated on first use and carried by the HTTP client configs. No listener is started.
/// </summary>
public sealed class AgentAuthTests : IDisposable
{
    private const string TestToken = "test-api-token-0123456789abcdefghijklmnop";
    private readonly TempConfig _tmp = new();
    private readonly string? _prevRequire = Environment.GetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN");
    private readonly string? _prevToken = Environment.GetEnvironmentVariable("DESKLUX_MCP_TOKEN");

    public AgentAuthTests()
    {
        Environment.SetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN", null);
        Environment.SetEnvironmentVariable("DESKLUX_MCP_TOKEN", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN", _prevRequire);
        Environment.SetEnvironmentVariable("DESKLUX_MCP_TOKEN", _prevToken);
        _tmp.Dispose();
    }

    private static DeskLuxConfig Cfg(string token = TestToken, bool requireAuth = true) =>
        new() { AgentRemoteToken = token, AgentRequireAuth = requireAuth };

    [Fact]
    public void LoopbackNeedsTheTokenByDefault()
    {
        var cfg = Cfg();
        Assert.True(cfg.IsTokenAuthRequired());
        Assert.Equal((false, false), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, null, false, cfg));
        Assert.Equal((false, false), DeskLuxAgentServer.AuthorizeRequest(IPAddress.IPv6Loopback, null, false, cfg));
        Assert.Equal((false, false), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, "wrong-token", true, cfg));
        Assert.Equal((true, true), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, TestToken, true, cfg));
    }

    [Fact]
    public void RequiredAuthWithoutAnyTokenFailsClosed()
    {
        Assert.Equal((false, false), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, null, false, Cfg(token: "")));
        Assert.Equal((false, false), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, "", true, Cfg(token: "")));
    }

    [Fact]
    public void OptOutRestoresUnauthenticatedLoopbackOnly()
    {
        var cfg = Cfg(requireAuth: false);
        Assert.Equal((true, false), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, null, false, cfg));
        Assert.Equal((false, false), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, "wrong-token", true, cfg));
        Assert.Equal((true, true), DeskLuxAgentServer.AuthorizeRequest(IPAddress.Loopback, TestToken, true, cfg));
        // Remote callers always need the token.
        var remote = IPAddress.Parse("192.0.2.10");
        Assert.Equal((false, false), DeskLuxAgentServer.AuthorizeRequest(remote, null, false, cfg));
        Assert.Equal((true, true), DeskLuxAgentServer.AuthorizeRequest(remote, TestToken, true, cfg));
    }

    [Fact]
    public void EnvironmentOverridesTheConfigSetting()
    {
        Environment.SetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN", "0");
        Assert.False(Cfg().IsTokenAuthRequired());
        Environment.SetEnvironmentVariable("DESKLUX_REQUIRE_TOKEN", "1");
        Assert.True(Cfg(requireAuth: false).IsTokenAuthRequired());
    }

    [Fact]
    public void TokenIsGeneratedOnceAndSaved()
    {
        string token = DeskLuxConfig.EnsureApiToken();
        Assert.True(token.Length >= 43, token.Length.ToString());
        Assert.Matches("^[A-Za-z0-9_-]+$", token);
        Assert.Equal(token, DeskLuxConfig.Load().AgentRemoteToken);
        Assert.Equal(token, DeskLuxConfig.EnsureApiToken());
    }

    [Fact]
    public void NoTokenIsGeneratedWhenAuthIsOptedOut()
    {
        var cfg = DeskLuxConfig.Load();
        cfg.AgentRequireAuth = false;
        Assert.True(cfg.Save());
        Assert.Equal("", DeskLuxConfig.EnsureApiToken());
        Assert.Equal("", DeskLuxConfig.Load().AgentRemoteToken);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("127.0.0.1:18432", true)]
    [InlineData("localhost:18432", true)]
    [InlineData("LOCALHOST.", true)]
    [InlineData("[::1]:18432", true)]
    [InlineData("100.64.0.10:18432", true)]
    [InlineData("rebind.example:18432", false)]
    [InlineData("rebind.example", false)]
    [InlineData("localhost.rebind.example:18432", false)]
    [InlineData("127.0.0.1.rebind.example", false)]
    [InlineData("1", false)]
    [InlineData("0x7f.1:18432", false)]
    public void DnsHostNeedsTheToken(string? host, bool allowedWithoutToken)
    {
        Assert.Equal(allowedWithoutToken, DeskLuxAgentServer.IsHostAllowed(host, tokenValid: false));
        Assert.True(DeskLuxAgentServer.IsHostAllowed(host, tokenValid: true));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("none", false)]
    [InlineData("same-origin", false)]
    [InlineData("Same-Origin", false)]
    [InlineData("same-site", true)]
    [InlineData("cross-site", true)]
    [InlineData("", true)]
    public void CrossSiteBrowserRequestsAreDetected(string? site, bool crossSite)
    {
        Assert.Equal(crossSite, DeskLuxAgentServer.IsBrowserCrossSite(site));
    }

    [Fact]
    public void HttpClientConfigsCarryTheToken()
    {
        string token = DeskLuxConfig.EnsureApiToken();
        var http = JsonNode.Parse(DeskLuxAgentServer.FormatMcpClientConfig("http"))!["mcpServers"]!["desklux"]!;
        Assert.Equal("Bearer " + token, http["headers"]!["Authorization"]!.GetValue<string>());
        var vscode = JsonNode.Parse(DeskLuxAgentServer.FormatMcpClientConfig("vscode"))!["servers"]!["desklux"]!;
        Assert.Equal("http", vscode["type"]!.GetValue<string>());
        Assert.Equal("Bearer " + token, vscode["headers"]!["Authorization"]!.GetValue<string>());
        var stdio = JsonNode.Parse(DeskLuxAgentServer.FormatMcpClientConfig("stdio"))!["mcpServers"]!["desklux"]!;
        Assert.Null(stdio["headers"]);
    }
}
