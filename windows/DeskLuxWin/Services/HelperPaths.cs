using System.IO;

namespace DeskLuxWin.Services;

/// <summary>
/// Locates the helpers that ship next to DeskLuxWin.exe (display-off.exe, desk-off.py,
/// desk-off.cmd, desk-brightness.cmd). windows/install.ps1 copies them into
/// <see cref="DefaultInstallDir"/> beside the exe, and build.ps1 stages them in the publish
/// folder, so the app's own directory is searched first. The legacy hand-copied location
/// ~/.local/bin is still honoured so existing installs keep working until install.ps1 is run.
/// A git checkout at a fixed path is never searched.
/// </summary>
public static class HelperPaths
{
    public const string DisplayOffExe = "display-off.exe";
    public const string DeskOffScript = "desk-off.py";

    /// <summary>Per-user install folder used by windows/install.ps1 and by the peer Mac's remote commands.</summary>
    public static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DeskLux");

    /// <summary>Directory DeskLuxWin.exe runs from (single-file publish: the folder holding the exe).</summary>
    public static string AppDirectory => AppContext.BaseDirectory;

    /// <summary>Pre-installer location the helpers were copied to by hand.</summary>
    public static string LegacyBinDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin");

    /// <summary>Directories searched for a helper, most preferred first, without duplicates.</summary>
    internal static IReadOnlyList<string> SearchDirectories(string appDirectory, string legacyBinDirectory)
    {
        var dirs = new List<string>();
        foreach (string d in new[] { appDirectory, legacyBinDirectory })
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(d));
            if (!dirs.Contains(full, StringComparer.OrdinalIgnoreCase)) dirs.Add(full);
        }
        return dirs;
    }

    /// <summary>
    /// Full path of the first existing <paramref name="fileName"/> in <see cref="SearchDirectories"/>,
    /// or null when no copy is installed.
    /// </summary>
    internal static string? Find(string fileName, string appDirectory, string legacyBinDirectory)
    {
        foreach (string dir in SearchDirectories(appDirectory, legacyBinDirectory))
        {
            string candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    /// <summary>
    /// True when DeskLuxWin runs with an elevated (administrator) token, for example from an old
    /// \DeskLuxWin-Tray task registered with highest privileges. Every helper location and the
    /// per-user Python are writable by unelevated code, so an elevated process never runs them.
    /// Fails closed: if the token cannot be inspected, the process is treated as elevated.
    /// </summary>
    public static bool RunningElevated { get; } = DetectElevated();

    private static bool DetectElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch (Exception)
        {
            return true;
        }
    }

    public const string ElevatedRefusal =
        "DeskLuxWin is running elevated; it does not run its user-writable display-power helpers with " +
        "administrator rights. Start it unelevated (windows/install.ps1 registers a least-privilege task).";

    public static string? Find(string fileName) =>
        RunningElevated ? null : Find(fileName, AppDirectory, LegacyBinDirectory);

    /// <summary>Where a missing helper is expected, for error messages.</summary>
    public static string ExpectedPath(string fileName) => Path.Combine(AppDirectory, fileName);

    /// <summary>
    /// Python 3 interpreter for desk-off.py, from fixed per-user and per-machine install locations
    /// only. A bare "python" resolved through PATH is never used. Returns the executable and the
    /// arguments that select Python 3 (the py launcher needs "-3"), or null when none is installed.
    /// </summary>
    public static (string Exe, string[] PrefixArgs)? FindPython()
    {
        if (RunningElevated) return null;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (string ver in new[] { "313", "314", "312", "311", "310", "39" })
        {
            foreach (string root in new[] { Path.Combine(localAppData, "Programs", "Python"), programFiles })
            {
                if (string.IsNullOrEmpty(root)) continue;
                string c = Path.Combine(root, "Python" + ver, "python.exe");
                if (File.Exists(c)) return (c, Array.Empty<string>());
            }
        }
        foreach (string launcher in new[]
                 {
                     Path.Combine(localAppData, "Programs", "Python", "Launcher", "py.exe"),
                     Path.Combine(windows, "py.exe")
                 })
        {
            if (File.Exists(launcher)) return (launcher, new[] { "-3" });
        }
        return null;
    }
}
