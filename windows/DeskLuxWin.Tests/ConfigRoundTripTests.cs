using System.IO;
using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

public sealed class ConfigRoundTripTests
{
    [Fact]
    public void ExampleConfigSurvivesLoadAndSave()
    {
        string exampleText = File.ReadAllText(Repo.PathOf("config", "config.example.json"));
        var example = JsonNode.Parse(exampleText)!.AsObject();
        using var tmp = new TempConfig(exampleText);

        var cfg = DeskLuxConfig.Load();
        Assert.Null(cfg.LoadError);
        Assert.True(cfg.Save());

        var saved = JsonNode.Parse(File.ReadAllText(tmp.Path))!.AsObject();
        foreach (var (key, value) in example)
        {
            if (key.StartsWith('$') || key.StartsWith('_')) continue;
            Assert.True(saved.ContainsKey(key), $"{key} was dropped by a load/save cycle");
            if (key == "version") continue;
            Assert.True(Equivalent(value, saved[key]), $"{key} changed by a load/save cycle: {value?.ToJsonString()} -> {saved[key]?.ToJsonString()}");
        }

        var reloaded = DeskLuxConfig.Load();
        Assert.Equal(cfg.ToJson(), reloaded.ToJson());
    }

    /// <summary>JSON equality where 1.0 and 1 are the same number (writers differ in how they print doubles).</summary>
    private static bool Equivalent(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is JsonObject oa && b is JsonObject ob)
            return oa.Count == ob.Count && oa.All(kv => ob.ContainsKey(kv.Key) && Equivalent(kv.Value, ob[kv.Key]));
        if (a is JsonArray aa && b is JsonArray ab)
            return aa.Count == ab.Count && aa.Zip(ab).All(p => Equivalent(p.First, p.Second));
        if (a is JsonValue va && b is JsonValue vb)
        {
            if (va.TryGetValue(out double da) && vb.TryGetValue(out double db)) return da == db;
            return va.ToJsonString() == vb.ToJsonString();
        }
        return false;
    }

    [Fact]
    public void UnreadableConfigIsNeverOverwritten()
    {
        const string broken = "{ \"targetNits\": 240, // hand edit\n }";
        using var tmp = new TempConfig(broken);
        var cfg = DeskLuxConfig.Load();
        Assert.NotNull(cfg.LoadError);
        Assert.False(cfg.Save());
        Assert.Equal(broken, File.ReadAllText(tmp.Path));
    }

    [Fact]
    public void MissingConfigIsCreatedWithDefaults()
    {
        using var tmp = new TempConfig();
        var cfg = DeskLuxConfig.Load();
        Assert.Null(cfg.LoadError);
        Assert.True(File.Exists(tmp.Path));
        Assert.Equal(240, cfg.TargetNits);
    }
}
