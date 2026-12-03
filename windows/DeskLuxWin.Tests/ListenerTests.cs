using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>
/// Listener behaviour of the embedded server: exclusive bind, a visible bind failure, and the
/// server identity proof the stdio proxy checks before it sends the token. Listeners use an
/// ephemeral loopback port (DESKLUX_MCP_PORT), never 18432.
/// </summary>
public sealed class ListenerTests : IDisposable
{
    private const string TestToken = "test-api-token-0123456789abcdefghijklmnop";
    private const string Nonce = "0123456789abcdef0123456789abcdef";
    private readonly TempConfig _tmp = new();
    private readonly string? _prevPort = Environment.GetEnvironmentVariable("DESKLUX_MCP_PORT");
    private readonly string? _prevToken = Environment.GetEnvironmentVariable("DESKLUX_MCP_TOKEN");
    private readonly string? _prevAllowHttp = Environment.GetEnvironmentVariable("DESKLUX_ALLOW_HTTP_TOKEN");

    public ListenerTests()
    {
        Environment.SetEnvironmentVariable("DESKLUX_MCP_TOKEN", TestToken);
        Environment.SetEnvironmentVariable("DESKLUX_ALLOW_HTTP_TOKEN", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DESKLUX_MCP_PORT", _prevPort);
        Environment.SetEnvironmentVariable("DESKLUX_MCP_TOKEN", _prevToken);
        Environment.SetEnvironmentVariable("DESKLUX_ALLOW_HTTP_TOKEN", _prevAllowHttp);
        _tmp.Dispose();
    }

    private static int FreeLoopbackPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public void ProofMatchesTheSharedVector()
    {
        // Same value as desklux_mcp.server_proof(TestToken, Nonce); DeskLux.app uses the same format.
        Assert.Equal("ad669499d1f102c508c265f6e28fd9c2787c49e2f75b0ab42f836f56f6715cc3",
            DeskLuxAgentServer.ComputeServerProof(TestToken, Nonce));
    }

    [Theory]
    [InlineData("nonce=" + Nonce, 200)]
    [InlineData("x=1&nonce=" + Nonce, 200)]
    [InlineData("nonce=0123", 400)]
    [InlineData("nonce=0123456789ABCDEF0123456789ABCDEF", 400)]
    [InlineData("", 400)]
    public void ProofResponseValidatesTheNonce(string query, int status)
    {
        var (code, _) = DeskLuxAgentServer.ServerProofResponse(query, new DeskLuxConfig { AgentRemoteToken = TestToken });
        Assert.Equal(status, code);
    }

    [Theory]
    [InlineData("http://127.0.0.1:18432", true)]
    [InlineData("http://localhost:18432", true)]
    [InlineData("http://[::1]:18432", true)]
    [InlineData("https://desk.example:8443", true)]
    [InlineData("http://192.0.2.10:18432", false)]
    [InlineData("http://desk.example:18432", false)]
    public void TokenIsSentInClearOnlyToLoopback(string url, bool allowed)
    {
        Assert.Equal(allowed, DeskLuxAgentServer.TokenTransportProblem(url) == null);
    }

    [Fact]
    public void BindFailureIsReportedAndSecondServerCannotShareThePort()
    {
        int port = FreeLoopbackPort();
        Environment.SetEnvironmentVariable("DESKLUX_MCP_PORT", port.ToString());

        using var first = new DeskLuxAgentServer(new DeskLuxCoordinator());
        first.Start();
        Assert.True(first.IsRunning, first.BindError);
        Assert.Null(first.BindError);

        using var second = new DeskLuxAgentServer(new DeskLuxCoordinator());
        int changes = 0;
        second.ListenerStateChanged += () => changes++;
        second.Start();
        Assert.False(second.IsRunning);
        Assert.Contains(port.ToString(), second.BindError);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task ProxyVerifiesTheRealServerAndRejectsOthers()
    {
        int port = FreeLoopbackPort();
        Environment.SetEnvironmentVariable("DESKLUX_MCP_PORT", port.ToString());
        using var server = new DeskLuxAgentServer(new DeskLuxCoordinator());
        server.Start();
        Assert.True(server.IsRunning, server.BindError);

        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        string baseUrl = $"http://127.0.0.1:{port}";
        Assert.Equal(DeskLuxAgentServer.ServerCheck.Ok, await DeskLuxAgentServer.VerifyLiveServerAsync(http, baseUrl, TestToken));
        Assert.Equal(DeskLuxAgentServer.ServerCheck.Failed, await DeskLuxAgentServer.VerifyLiveServerAsync(http, baseUrl, "some-other-token"));

        server.Stop();
        Assert.Equal(DeskLuxAgentServer.ServerCheck.Unreachable, await DeskLuxAgentServer.VerifyLiveServerAsync(http, baseUrl, TestToken));
    }
}
