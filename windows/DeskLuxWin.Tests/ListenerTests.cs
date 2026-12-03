using System.IO;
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
        // Same value as desklux_mcp.server_proof(TestToken, Nonce, "127.0.0.1", 18432); DeskLux.app uses the same format.
        Assert.Equal("b3884e84ea3003b62957f86deb9f85ee7db1e2df7b3f79650405ad8f4a99c660",
            DeskLuxAgentServer.ComputeServerProof(TestToken, Nonce, "127.0.0.1", 18432));
    }

    [Theory]
    [InlineData("http://127.0.0.1:18432", "127.0.0.1", 18432, true)]
    [InlineData("http://127.0.0.1:18432", "::ffff:127.0.0.1", 18432, true)]
    [InlineData("http://127.0.0.1:18432", "127.0.0.1", 18433, false)]
    [InlineData("http://127.0.0.1:18432", "192.0.2.10", 18432, false)]
    [InlineData("http://127.0.0.1:18432", "::1", 18432, false)]
    [InlineData("http://localhost:18432", "::1", 18432, true)]
    [InlineData("http://localhost:18432", "192.0.2.10", 18432, false)]
    [InlineData("http://[::1]:18432", "::1", 18432, true)]
    [InlineData("http://192.0.2.10:18432", "192.0.2.10", 18432, true)]
    [InlineData("http://192.0.2.10:18432", "127.0.0.1", 18432, false)]
    [InlineData("http://127.0.0.1:18432", "not-an-ip", 18432, false)]
    [InlineData("https://desk.example:8443", "127.0.0.1", 18432, true)]
    public void ProofEndpointMustBeTheAddressConnectedTo(string url, string ip, int port, bool ok)
    {
        Assert.Equal(ok, DeskLuxAgentServer.ProofEndpointMatches(url, ip, port));
    }

    [Theory]
    [InlineData("nonce=" + Nonce, 200)]
    [InlineData("x=1&nonce=" + Nonce, 200)]
    [InlineData("nonce=0123", 400)]
    [InlineData("nonce=0123456789ABCDEF0123456789ABCDEF", 400)]
    [InlineData("", 400)]
    public void ProofResponseValidatesTheNonce(string query, int status)
    {
        var (code, _) = DeskLuxAgentServer.ServerProofResponse(query, new DeskLuxConfig { AgentRemoteToken = TestToken },
            new IPEndPoint(IPAddress.Loopback, 18432));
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

    [Theory]
    [InlineData(new string[0], 0, 0)]
    [InlineData(new[] { "Content-Length: 12" }, 12, 0)]
    [InlineData(new[] { "content-length:  7 ", "Content-Length: 7" }, 7, 0)]
    [InlineData(new[] { "Content-Length: 7", "Content-Length: 8" }, 0, 400)]
    [InlineData(new[] { "Content-Length: abc" }, 0, 400)]
    [InlineData(new[] { "Content-Length: -1" }, 0, 400)]
    [InlineData(new[] { "Content-Length: 999999999999999" }, 0, 400)]
    [InlineData(new[] { "Content-Length: 262145" }, 0, 413)]
    public void ContentLengthIsValidated(string[] headers, int length, int error)
    {
        Assert.Equal((length, error), DeskLuxAgentServer.ParseContentLength(headers));
    }

    private static async Task<string> RawRequestAsync(int port, string request, bool closeSend = false)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var stream = tcp.GetStream();
        if (request.Length > 0) await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(request));
        if (closeSend) tcp.Client.Shutdown(SocketShutdown.Send);
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await stream.CopyToAsync(ms, cts.Token);
        return System.Text.Encoding.ASCII.GetString(ms.ToArray());
    }

    private DeskLuxAgentServer StartServer(out int port)
    {
        port = FreeLoopbackPort();
        Environment.SetEnvironmentVariable("DESKLUX_MCP_PORT", port.ToString());
        var server = new DeskLuxAgentServer(new DeskLuxCoordinator());
        server.Start();
        Assert.True(server.IsRunning, server.BindError);
        return server;
    }

    [Fact]
    public async Task BadRequestsAreAnsweredNotDropped()
    {
        using var server = StartServer(out int port);
        string auth = $"Authorization: Bearer {TestToken}\r\nHost: 127.0.0.1\r\n";

        Assert.StartsWith("HTTP/1.1 400", await RawRequestAsync(port, $"POST /mcp HTTP/1.1\r\n{auth}Content-Length: abc\r\n\r\n"));
        Assert.StartsWith("HTTP/1.1 413", await RawRequestAsync(port, $"POST /mcp HTTP/1.1\r\n{auth}Content-Length: 999999\r\n\r\n"));
        // A non-string JSON-RPC method used to throw outside the handler's own error handling.
        string body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":42}";
        string resp = await RawRequestAsync(port, $"POST /mcp HTTP/1.1\r\n{auth}Content-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}");
        Assert.Matches("^HTTP/1.1 (200|400|500) ", resp);
    }

    [Fact]
    public async Task IdleConnectionGetsRequestTimeout()
    {
        var previous = DeskLuxAgentServer.RequestReadTimeout;
        DeskLuxAgentServer.RequestReadTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            using var server = StartServer(out int port);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string resp = await RawRequestAsync(port, "GET /openapi.json HTTP/1.1\r\n");
            Assert.StartsWith("HTTP/1.1 408", resp);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        }
        finally
        {
            DeskLuxAgentServer.RequestReadTimeout = previous;
        }
    }

    [Fact]
    public async Task ConnectionsBeyondTheLimitGetServerBusy()
    {
        using var server = StartServer(out int port);
        var idle = new List<TcpClient>();
        try
        {
            for (int i = 0; i < DeskLuxAgentServer.MaxConnections; i++)
            {
                var c = new TcpClient();
                await c.ConnectAsync(IPAddress.Loopback, port);
                idle.Add(c);
            }
            await Task.Delay(300);
            string resp = await RawRequestAsync(port, "");
            Assert.StartsWith("HTTP/1.1 503", resp);
            Assert.Contains("server_busy", resp);
        }
        finally
        {
            foreach (var c in idle) c.Dispose();
        }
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

        // A squatter on another port that relays the check gets a proof for the real server's port.
        Assert.Equal(DeskLuxAgentServer.ServerCheck.Failed,
            await DeskLuxAgentServer.VerifyLiveServerAsync(new HttpClient(new RelayHandler(port)), $"http://127.0.0.1:{port + 1}", TestToken));

        server.Stop();
        Assert.Equal(DeskLuxAgentServer.ServerCheck.Unreachable, await DeskLuxAgentServer.VerifyLiveServerAsync(http, baseUrl, TestToken));
    }

    /// <summary>Forwards every request to the real server's port, as a relaying squatter would.</summary>
    private sealed class RelayHandler : HttpClientHandler
    {
        private readonly int _realPort;
        public RelayHandler(int realPort) => _realPort = realPort;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var b = new UriBuilder(request.RequestUri!) { Port = _realPort };
            request.RequestUri = b.Uri;
            return base.SendAsync(request, cancellationToken);
        }
    }
}
