using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>ToSanitizedJson redacts secrets at any depth and credentials embedded in URLs (same rules as desklux_mcp.sanitize_config).</summary>
public sealed class ConfigRedactionTests
{
    private const string Owner = "placeholder-owner-token-0123456789abcdef";
    private const string Nested = "placeholder-nested-secret";
    private const string UrlPassword = "placeholder-url-password";

    [Fact]
    public void SecretsAtAnyDepthAndUrlUserInfoAreRedacted()
    {
        var cfg = TempConfig.LoadMerged(new JsonObject
        {
            ["agentRemoteToken"] = Owner,
            ["peers"] = new JsonArray(new JsonObject
            {
                ["name"] = "mac", ["os"] = "macos", ["enabled"] = true,
                ["url"] = $"https://user:{UrlPassword}@mac.example.ts.net:8443/path",
                ["apiToken"] = Nested
            }),
            ["peerUrl"] = $"https://only-user@win.example.ts.net:8443",
            ["integrations"] = new JsonObject { ["hue"] = new JsonObject { ["clientSecret"] = Nested, ["host"] = "hue.example" } },
            ["displays"] = new JsonObject { ["swift"] = new JsonObject { ["vendorPassword"] = Nested } },
            ["emptyToken"] = ""
        });

        string json = cfg.ToSanitizedJson();
        Assert.DoesNotContain(Owner, json);
        Assert.DoesNotContain(Nested, json);
        Assert.DoesNotContain(UrlPassword, json);
        Assert.DoesNotContain("only-user", json);

        var root = JsonNode.Parse(json)!.AsObject();
        Assert.Equal("https://***REDACTED***@mac.example.ts.net:8443/path", root["peers"]![0]!["url"]!.GetValue<string>());
        Assert.Equal("***REDACTED***", root["peers"]![0]!["apiToken"]!.GetValue<string>());
        Assert.Equal("mac", root["peers"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("https://***REDACTED***@win.example.ts.net:8443", root["peerUrl"]!.GetValue<string>());
        Assert.Equal("hue.example", root["integrations"]!["hue"]!["host"]!.GetValue<string>());
        Assert.Equal("***REDACTED***", root["integrations"]!["hue"]!["clientSecret"]!.GetValue<string>());
        Assert.Equal("***REDACTED***", root["displays"]!["swift"]!["vendorPassword"]!.GetValue<string>());
        Assert.Equal("", root["emptyToken"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("https://host.example:8443", "https://host.example:8443")]
    [InlineData("https://a:b@host.example/x@y", "https://***REDACTED***@host.example/x@y")]
    [InlineData("ssh://a@b@host.example", "ssh://***REDACTED***@host.example")]
    [InlineData("not a url user@host", "not a url user@host")]
    [InlineData("mailto:user@example.com", "mailto:user@example.com")]
    public void UrlUserInfo(string input, string expected) =>
        Assert.Equal(expected, DeskLuxConfig.RedactUrlUserInfo(input));
}
