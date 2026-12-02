using System.Text.Json.Nodes;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>spec/golden/curve_vectors.json against DeskLuxConfig (the same file is asserted by pytest).</summary>
public sealed class CurveVectorTests
{
    private const double Tol = 1e-9;
    private static readonly JsonObject Vectors = Repo.ReadJson("spec", "golden", "curve_vectors.json");
    private static readonly Dictionary<string, DeskLuxConfig> Configs = new();

    private static DeskLuxConfig Cfg(JsonNode? name)
    {
        string key = name!.GetValue<string>();
        if (!Configs.TryGetValue(key, out var cfg))
        {
            cfg = TempConfig.LoadMerged(Vectors["configs"]![key]!.AsObject());
            Configs[key] = cfg;
        }
        return cfg;
    }

    private static IEnumerable<JsonObject> Cases(string key) => Vectors[key]!.AsArray().Select(n => n!.AsObject());

    private static List<double[]> Curve(JsonNode? node) =>
        node!.AsArray().Select(p => p!.AsArray().Select(v => v!.GetValue<double>()).ToArray()).ToList();

    private static double D(JsonObject c, string k) => c[k]!.GetValue<double>();

    [Fact]
    public void InterpolateForward()
    {
        foreach (var c in Cases("interp_forward"))
            Assert.Equal(D(c, "expected"), DeskLuxConfig.InterpolateForward(Curve(c["curve"]), D(c, "x")), Tol);
    }

    [Fact]
    public void InterpolateInverse()
    {
        foreach (var c in Cases("interp_inverse"))
            Assert.Equal(D(c, "expected"), DeskLuxConfig.InterpolateInverse(Curve(c["curve"]), D(c, "y")), Tol);
    }

    [Fact]
    public void ClampTargetNits()
    {
        foreach (var c in Cases("clamp_target_nits"))
            Assert.Equal(D(c, "expected"), Cfg(c["config"]).ClampTargetNits(D(c, "nits")), Tol);
    }

    [Fact]
    public void StepNits()
    {
        foreach (var c in Cases("step_nits"))
        {
            double got = Cfg(c["config"]).StepNits(D(c, "current"), c["delta"]!.GetValue<int>());
            Assert.True(Math.Abs(D(c, "expected") - got) < Tol, $"step_nits {c.ToJsonString()} -> {got}");
        }
    }

    [Fact]
    public void NitsToLegionWmi()
    {
        foreach (var c in Cases("nits_to_legion_wmi"))
        {
            int got = Cfg(c["config"]).NitsToLegionWmi(D(c, "nits"));
            Assert.True(c["expected"]!.GetValue<int>() == got, $"nits_to_legion_wmi {c.ToJsonString()} -> {got}");
        }
    }

    [Fact]
    public void LegionWmiToNits()
    {
        foreach (var c in Cases("legion_wmi_to_nits"))
            Assert.Equal(D(c, "expected"), Cfg(c["config"]).LegionWmiToNits(c["wmi"]!.GetValue<int>()), Tol);
    }

    [Fact]
    public void NitsToSwiftSdrPercent()
    {
        foreach (var c in Cases("nits_to_swift_sdr_percent"))
        {
            int got = Cfg(c["config"]).NitsToSwiftSdrPercent(D(c, "nits"));
            Assert.True(c["expected"]!.GetValue<int>() == got, $"nits_to_swift_sdr_percent {c.ToJsonString()} -> {got}");
        }
    }

    [Fact]
    public void SwiftSdrPercentToNits()
    {
        foreach (var c in Cases("swift_sdr_percent_to_nits"))
            Assert.Equal(D(c, "expected"), Cfg(c["config"]).SwiftSdrPercentToNits(D(c, "percent")), Tol);
    }

    [Fact]
    public void NitsToRetinaNits()
    {
        foreach (var c in Cases("nits_to_retina_nits"))
            Assert.Equal(D(c, "expected"), Cfg(c["config"]).NitsToRetinaNits(D(c, "nits")), Tol);
    }

    [Fact]
    public void RetinaNitsToTargetNits()
    {
        foreach (var c in Cases("retina_nits_to_target_nits"))
            Assert.Equal(D(c, "expected"), Cfg(c["config"]).RetinaNitsToTargetNits(D(c, "retina_nits")), Tol);
    }

    [Fact]
    public void NitsToSwiftHdrSdrWhite()
    {
        foreach (var c in Cases("nits_to_swift_hdr_sdr_white"))
        {
            uint got = Cfg(c["config"]).NitsToSwiftHdrSdrWhite(D(c, "nits"));
            Assert.True(c["expected"]!.GetValue<uint>() == got, $"nits_to_swift_hdr_sdr_white {c.ToJsonString()} -> {got}");
        }
    }
}
