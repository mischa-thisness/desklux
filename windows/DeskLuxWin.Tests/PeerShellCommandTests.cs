using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>
/// PeerShellCommand against spec/contracts/peer-shell-quoting.json (the same vectors are asserted
/// for the Python desk-off / desk-brightness scripts by tests/test_peer_commands.py).
/// </summary>
public sealed class PeerShellCommandTests
{
    private static readonly JsonObject Vectors = Repo.ReadJson("spec", "contracts", "peer-shell-quoting.json");

    [Fact]
    public void ArgQuotesLikeShlex()
    {
        foreach (var node in Vectors["bash"]!.AsArray())
        {
            var c = node!.AsObject();
            Assert.Equal(c["quoted"]!.GetValue<string>(), PeerShellCommand.Arg(c["input"]!.GetValue<string>()));
        }
    }

    [Fact]
    public void ArgRejectsControlCharacters()
    {
        foreach (var node in Vectors["bash_rejected"]!.AsArray())
            Assert.Throws<ArgumentException>(() => PeerShellCommand.Arg(node!.GetValue<string>()));
    }

    [Fact]
    public void ValidateRejectsMultiLineCommands()
    {
        PeerShellCommand.Validate("echo OK");
        Assert.Throws<ArgumentException>(() => PeerShellCommand.Validate("echo OK\nreboot"));
        Assert.Throws<ArgumentException>(() => PeerShellCommand.Validate(""));
    }

    [Fact]
    public void NumberIsInvariantAndFinite()
    {
        Assert.Equal("0.125", PeerShellCommand.Number(0.125, "F3"));
        Assert.Equal("240.0", PeerShellCommand.Number(240, "F1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PeerShellCommand.Number(double.NaN, "F1"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PeerShellCommand.Number(double.PositiveInfinity, "F1"));
    }

    [Fact]
    public void BetterDisplayCurlEncodesNameAndQuotesUrl()
    {
        string cmd = PeerShellCommand.BetterDisplayCurl("set", "Studio 'Display' $(x)", "brightness=0.500", "0.9");
        Assert.Equal(
            "curl -sS --connect-timeout 0.4 --max-time 0.9 " +
            "'http://127.0.0.1:55777/set?name=Studio%20%27Display%27%20%24%28x%29&brightness=0.500'",
            cmd);
    }

    [Fact]
    public void BetterDisplayCurlRejectsUnencodedQueryAndUnknownVerb()
    {
        Assert.Throws<ArgumentException>(() => PeerShellCommand.BetterDisplayCurl("set", "Retina", "x='; reboot", "0.9"));
        Assert.Throws<ArgumentException>(() => PeerShellCommand.BetterDisplayCurl("rm", "Retina", "", "0.9"));
        Assert.Throws<ArgumentException>(() => PeerShellCommand.BetterDisplayCurl("get", "Retina", "", "0.9; id"));
    }

    [Fact]
    public void DeskLuxAppQuotesEveryArgument()
    {
        Assert.Equal(
            "/Applications/DeskLux.app/Contents/MacOS/DeskLux set 240 --local --display swift --json",
            PeerShellCommand.DeskLuxApp("set", "240", "--local", "--display", "swift", "--json"));
        Assert.Equal(
            "/Applications/DeskLux.app/Contents/MacOS/DeskLux patch 'a b'",
            PeerShellCommand.DeskLuxApp("patch", "a b"));
    }

    [Fact]
    public void LuaStringEscapesQuotesAndBackslashes()
    {
        Assert.Equal(@"'it\'s \\ ok'", PeerShellCommand.LuaString(@"it's \ ok"));
        Assert.Throws<ArgumentException>(() => PeerShellCommand.LuaString("a\nb"));
    }
}
