using System.IO;
using DeskLuxWin.Services;
using Xunit;

namespace DeskLuxWin.Tests;

/// <summary>Helpers resolve from the app's own folder first, then the legacy ~/.local/bin; never from a checkout.</summary>
public sealed class HelperPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "desklux-helpers-" + Guid.NewGuid().ToString("N"));

    private string AppDir => Path.Combine(_root, "Programs", "DeskLux");
    private string LegacyDir => Path.Combine(_root, "home", ".local", "bin");

    public HelperPathsTests()
    {
        Directory.CreateDirectory(AppDir);
        Directory.CreateDirectory(LegacyDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string Touch(string dir, string name)
    {
        string path = Path.Combine(dir, name);
        File.WriteAllText(path, "");
        return path;
    }

    [Fact]
    public void AppDirectoryWinsOverLegacyBin()
    {
        string legacy = Touch(LegacyDir, HelperPaths.DisplayOffExe);
        Assert.Equal(legacy, HelperPaths.Find(HelperPaths.DisplayOffExe, AppDir, LegacyDir));

        string installed = Touch(AppDir, HelperPaths.DisplayOffExe);
        Assert.Equal(installed, HelperPaths.Find(HelperPaths.DisplayOffExe, AppDir, LegacyDir));
    }

    [Fact]
    public void MissingHelperIsNull()
    {
        Assert.Null(HelperPaths.Find(HelperPaths.DeskOffScript, AppDir, LegacyDir));
    }

    [Fact]
    public void SearchDirectoriesAreAppThenLegacyWithoutDuplicates()
    {
        var dirs = HelperPaths.SearchDirectories(AppDir + Path.DirectorySeparatorChar, LegacyDir);
        Assert.Equal(new[] { AppDir, LegacyDir }, dirs);
        Assert.Single(HelperPaths.SearchDirectories(AppDir, AppDir.ToUpperInvariant()));
    }

    [Fact]
    public void DefaultInstallDirIsPerUserPrograms()
    {
        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DeskLux");
        Assert.Equal(expected, HelperPaths.DefaultInstallDir);
    }

    [Fact]
    public void PythonIsNeverABarePathLookup()
    {
        var py = HelperPaths.FindPython();
        if (py is { } found) Assert.True(Path.IsPathFullyQualified(found.Exe), found.Exe);
    }

    [Fact]
    public void ElevatedProcessRunsNoUserWritableHelper()
    {
        if (!HelperPaths.RunningElevated) return;
        Assert.Null(HelperPaths.Find(HelperPaths.DisplayOffExe));
        Assert.Null(HelperPaths.Find(HelperPaths.DeskOffScript));
        Assert.Null(HelperPaths.FindPython());
        Assert.Equal(HelperPaths.ElevatedRefusal, DeskLuxCoordinator.MissingDeskOffHelperMessage("x", true));
    }

    [Fact]
    public void PInvokesLoadOnlyFromSystem32()
    {
        var attr = typeof(HelperPaths).Assembly
            .GetCustomAttributes(typeof(System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute), false)
            .Cast<System.Runtime.InteropServices.DefaultDllImportSearchPathsAttribute>()
            .SingleOrDefault();
        Assert.NotNull(attr);
        Assert.Equal(System.Runtime.InteropServices.DllImportSearchPath.System32, attr!.Paths);
    }

    // Mirrors sleep_legion_displays in windows/bin/desk-off.py, which the local-only fallback replaces.
    [Theory]
    [InlineData(false, false, 220, false, "--delay 220")]
    [InlineData(true, false, 220, false, "--keep-awake --delay 220")]
    [InlineData(false, true, 0, false, "--lock --now")]
    [InlineData(true, true, 50000, true, "--keep-awake --lock --delay 30000 --dry-run")]
    [InlineData(false, false, -5, true, "--now --dry-run")]
    public void DisplayOffExeArgvMatchesDeskOffPy(bool keepAwake, bool lockWs, int delayMs, bool dryRun, string expected)
    {
        Assert.Equal(expected, string.Join(' ', DeskLuxCoordinator.BuildDisplayOffExeArgs(keepAwake, lockWs, delayMs, dryRun)));
    }
}
