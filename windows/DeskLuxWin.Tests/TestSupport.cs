using System.IO;
using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

// Tests point DESKLUX_CONFIG_PATH (process-wide) at throwaway files, so they must not run in parallel.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace DeskLuxWin.Tests;

internal static class Repo
{
    private static readonly Lazy<string> RootLazy = new(() =>
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "spec", "golden", "curve_vectors.json")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root (spec/golden) not found above " + AppContext.BaseDirectory);
    });

    public static string Root => RootLazy.Value;

    public static string PathOf(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    public static JsonObject ReadJson(params string[] parts) =>
        JsonNode.Parse(File.ReadAllText(PathOf(parts)))!.AsObject();
}

/// <summary>
/// Points DESKLUX_CONFIG_PATH at a file in a fresh temp directory for the lifetime of the object,
/// so no test ever reads or writes the user's real config.json. Never touches hardware or port 18432.
/// </summary>
internal sealed class TempConfig : IDisposable
{
    private readonly string? _previous;

    public string Dir { get; }
    public string Path { get; }

    public TempConfig(string? json = null)
    {
        _previous = Environment.GetEnvironmentVariable("DESKLUX_CONFIG_PATH");
        Dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "desklux-xunit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Dir);
        Path = System.IO.Path.Combine(Dir, "config.json");
        if (json != null) File.WriteAllText(Path, json);
        Environment.SetEnvironmentVariable("DESKLUX_CONFIG_PATH", Path);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DESKLUX_CONFIG_PATH", _previous);
        try { Directory.Delete(Dir, recursive: true); } catch { }
    }

    /// <summary>Built-in defaults deep-merged with <paramref name="overrides"/>, loaded through the real loader.</summary>
    public static DeskLuxConfig LoadMerged(JsonObject? overrides)
    {
        var merged = JsonNode.Parse(DeskLuxConfig.DefaultConfigJson())!.AsObject();
        if (overrides != null) DeepMerge(merged, overrides);
        using var tmp = new TempConfig(merged.ToJsonString());
        var cfg = DeskLuxConfig.Load();
        Assert.Null(cfg.LoadError);
        return cfg;
    }

    private static void DeepMerge(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source)
        {
            if (value is JsonObject srcObj && target[key] is JsonObject dstObj)
                DeepMerge(dstObj, srcObj);
            else
                target[key] = value?.DeepClone();
        }
    }
}
