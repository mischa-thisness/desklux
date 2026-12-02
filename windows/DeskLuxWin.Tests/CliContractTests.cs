using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>Command-line contracts: the desk-off.py argv the coordinator builds and the CLI's own flag check.</summary>
public sealed class CliContractTests
{
    [Fact]
    public void DeskOffArgvMatchesSharedContract()
    {
        var contract = Repo.ReadJson("spec", "contracts", "desk-off-argv.json");
        var cases = contract["windows"]!.AsArray().Select(n => n!.AsObject()).ToList();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            var i = c["input"]!.AsObject();
            bool B(string k) => i[k]!.GetValue<bool>();
            List<string> got = c["kind"]!.GetValue<string>() == "wake"
                ? DeskLuxCoordinator.BuildDeskWakeArgs(B("includeLocal"), B("includePeer"))
                : DeskLuxCoordinator.BuildDeskOffArgs(
                    B("includeLocal"), B("includePeer"), B("keepAwake"), B("muteSonos"), B("lockWorkstation"),
                    i["delayMs"]!.GetValue<int>(), B("dryRun"));
            var expected = c["argv"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
            Assert.True(expected.SequenceEqual(got),
                $"{c["name"]}: expected [{string.Join(' ', expected)}] got [{string.Join(' ', got)}]");
        }
    }

    [Theory]
    [InlineData("wake --peer-only --json")]
    [InlineData("displays-off --local --delay 300 --dry-run --json")]
    [InlineData("displays-off --delay=300")]
    [InlineData("set 240 --display legion --raw --local --json")]
    [InlineData("step -1 --osd")]
    [InlineData("calibrate --nits 200 --legion 62 --retina 241 --swift-sdr 80")]
    [InlineData("--toggle")]
    [InlineData("status --LOCAL --Json")]
    public void KnownFlagsAreAccepted(string args) => Assert.Null(CliRunner.FindUnknownFlag(args.Split(' ')));

    [Theory]
    [InlineData("wake --peer", "--peer")]
    [InlineData("displays-off --delay-ms 300", "--delay-ms")]
    [InlineData("displays-off --no-sonos", "--no-sonos")]
    [InlineData("set 240 --locall", "--locall")]
    [InlineData("status --json --verbose=1", "--verbose")]
    public void UnknownFlagsAreReported(string args, string expected) => Assert.Equal(expected, CliRunner.FindUnknownFlag(args.Split(' ')));
}
