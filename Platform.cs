using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClipHarbor;

/// <summary>Everything that differs between Windows, macOS and Linux.</summary>
public static class Platform
{
    public static bool IsWindows => OperatingSystem.IsWindows();
    public static bool IsMac => OperatingSystem.IsMacOS();
    public static bool IsLinux => OperatingSystem.IsLinux();
    public static bool IsArm => RuntimeInformation.OSArchitecture == Architecture.Arm64;
    public static bool IsAndroid => OperatingSystem.IsAndroid();

    /// <summary>Set by the Android app, which has its own ways to find folders, open files and show notices.</summary>
    public static Func<string>? AndroidVideosDir;
    public static Action<string>? AndroidOpen;
    public static Action<string, string>? AndroidNotify;

    /// <summary>The .AppImage file this copy runs from (Linux), or null. Inside an AppImage the program runs
    /// from a temporary read-only folder ($APPDIR), so anything that starts or replaces the app must use
    /// the .AppImage file ($APPIMAGE) instead. Both are checked, so a variable inherited from another
    /// AppImage that started this copy isn't taken for ours.</summary>
    public static string? AppImage
    {
        get
        {
            if (!IsLinux) return null;
            var file = Environment.GetEnvironmentVariable("APPIMAGE");
            var dir = Environment.GetEnvironmentVariable("APPDIR");
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(file) || string.IsNullOrEmpty(dir) || exe == null || !File.Exists(file)) return null;
            return exe.StartsWith(dir.TrimEnd('/') + "/", StringComparison.Ordinal) ? file : null;
        }
    }

    /// <summary>Running inside a Flatpak (from the ClipHarbor Flatpak repository). The app is then read-only and updated by
    /// the system, comes with its own yt-dlp and ffmpeg, and reaches the desktop through portals.</summary>
    public static bool IsFlatpak { get; } = IsLinux && File.Exists("/.flatpak-info");

    /// <summary>Running as a snap (from the Snap Store, snap/snapcraft.yaml). Like the Flatpak it's read-only, updated
    /// by the system and comes with its own yt-dlp and ffmpeg; the Deno helper still installs as usual.</summary>
    public static bool IsSnap { get; } = IsLinux && Environment.GetEnvironmentVariable("SNAP_NAME") is { Length: > 0 }
        && Environment.GetEnvironmentVariable("SNAP") is { Length: > 0 };

    /// <summary>Flatpak or snap: the app is updated by the system, never by its own updater.</summary>
    public static bool UpdatedBySystem => IsFlatpak || IsSnap;

    /// <summary>The yt-dlp that comes with a Flatpak or snap (it can't change; a copy in ToolsDir updates itself).</summary>
    public static string? BundledEngine => IsFlatpak ? "/app/bin/yt-dlp"
        : IsSnap ? Path.Combine(Environment.GetEnvironmentVariable("SNAP")!, "bin", "yt-dlp") : null;

    /// <summary>The person's real home folder. A snap's HOME is its own folder under ~/snap.</summary>
    public static string RealHome =>
        IsSnap && Environment.GetEnvironmentVariable("SNAP_REAL_HOME") is { Length: > 0 } real ? real : Home;

    /// <summary>The program file to start, register or replace: the .AppImage when there is one.</summary>
    public static string? AppPath => AppImage ?? Environment.ProcessPath;

    /// <summary>File name of a program: "yt-dlp.exe" on Windows, "yt-dlp" elsewhere.</summary>
    public static string Exe(string name) => IsWindows ? name + ".exe" : name;

    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Where the download list and settings are saved.</summary>
    public static string DataDir
    {
        get
        {
            // CLIPHARBOR_DATA_DIR lets testers run a copy with its own list and settings.
            var d = Environment.GetEnvironmentVariable("CLIPHARBOR_DATA_DIR") is { Length: > 0 } custom ? custom
                : IsMac
                ? Path.Combine(Home, "Library", "Application Support", "ClipHarbor")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipHarbor");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    /// <summary>Where the download engine and converter are installed.</summary>
    public static string ToolsDir
    {
        get
        {
            // CLIPHARBOR_TOOLS_DIR lets testers try engine installs without touching the real copy.
            var d = Environment.GetEnvironmentVariable("CLIPHARBOR_TOOLS_DIR") is { Length: > 0 } custom ? custom
                // A snap's own folder is copied for every new version it gets; the tools (Deno is big) go
                // in the folder that all versions share instead.
                : IsSnap && Environment.GetEnvironmentVariable("SNAP_USER_COMMON") is { Length: > 0 } common
                ? Path.Combine(common, "tools")
                : IsMac
                ? Path.Combine(Home, "Library", "Application Support", "ClipHarbor", "tools")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipHarbor", "tools");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static string VideosDir()
    {
        if (AndroidVideosDir != null) return AndroidVideosDir();
        var v = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (IsMac) v = Path.Combine(Home, "Movies");
        // In a snap, HOME is the snap's own folder, which is copied for every update and removed later; the same
        // folder in the real home is the one people mean (it may have a local name, like ~/Vidéos).
        if (IsSnap && v.Length > 0 && RealHome != Home && Path.GetRelativePath(Home, v) is { } rel && !rel.StartsWith("..") && !Path.IsPathRooted(rel))
            v = Path.Combine(RealHome, rel);
        if (string.IsNullOrEmpty(v) || (IsLinux && !Directory.Exists(v)))
        {
            var guess = Path.Combine(RealHome, "Videos");
            v = Directory.Exists(guess) || !IsLinux ? guess : RealHome;
        }
        return v;
    }

    /// <summary>Folders to look in besides PATH. Apps started from the Dock or a menu often get a short PATH.</summary>
    public static IEnumerable<string> ExtraToolDirs()
    {
        var denoBin = Path.Combine(Home, ".deno", "bin");
        if (IsMac) return new[] { denoBin, "/opt/homebrew/bin", "/usr/local/bin", "/opt/local/bin" };
        if (IsLinux) return new[] { denoBin, Path.Combine(Home, ".local", "bin"), "/usr/local/bin", "/usr/bin", "/snap/bin" };
        return new[] { denoBin };
    }

    public static void MakeExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch { }
    }

    static void Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process.Start(psi)?.Dispose();
        }
        catch { }
    }

    /// <summary>Opens a file or web address with the program the system uses for it.</summary>
    public static void Open(string target)
    {
        if (AndroidOpen != null) { AndroidOpen(target); return; }
        if (IsWindows)
        {
            try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); } catch { }
        }
        else Run(IsMac ? "open" : "xdg-open", target);
    }

    public static void ShowInFolder(string file)
    {
        if (IsWindows)
        {
            // Explorer wants /select,"path" with only the path quoted; quoting the whole argument
            // (what ArgumentList does for paths with spaces) opens the folder without selecting.
            try { Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + file + "\"") { UseShellExecute = false })?.Dispose(); } catch { }
        }
        else if (IsMac) Run("open", "-R", file);
        else Open(Path.GetDirectoryName(file) ?? file);
    }

    public static void OpenFolder(string dir)
    {
        if (IsWindows) Run("explorer.exe", dir);
        else Open(dir);
    }

    static string? _timePattern;

    /// <summary>How this computer writes a time: "h:mm tt" (7:24 AM) or "HH:mm" (07:24).
    /// Windows and Linux settings come with the region format; on a Mac the separate
    /// "24-hour time" switch is read as well.</summary>
    public static string TimePattern => _timePattern ??= FindTimePattern();

    static string FindTimePattern()
    {
        if (IsMac)
        {
            if (MacSetting("AppleICUForce24HourTime") == "1") return "HH:mm";
            if (MacSetting("AppleICUForce12HourTime") == "1") return "h:mm tt";
        }
        return System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern;
    }

    static string? MacSetting(string key)
    {
        try
        {
            var psi = new ProcessStartInfo("defaults") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "read", "-g", key }) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(2000);
            return p.ExitCode == 0 ? text : null;
        }
        catch { return null; }
    }

    public static string FileManagerName => IsWindows ? "File Explorer" : IsMac ? "Finder" : "your file manager";

    /// <summary>A small system notice. On Windows the taskbar button flashes instead.</summary>
    public static void Notify(string title, string body, IntPtr windowHandle)
    {
        if (AndroidNotify != null) AndroidNotify(title, body);
        else if (IsMac)
            Run("osascript", "-e", $"display notification {AppleText(body)} with title {AppleText(title)}");
        else if (IsFlatpak)
            Portal("org.freedesktop.portal.Notification.AddNotification", "'done'",
                $"{{'title': <{GText(title)}>, 'body': <{GText(body)}>}}");
        else if (IsLinux)
            Run("notify-send", "--app-name=ClipHarbor", title, body);
        else if (IsWindows && windowHandle != IntPtr.Zero)
            Flash(windowHandle);
    }

    static string AppleText(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>A text value written for gdbus (GVariant text format).</summary>
    public static string GText(string s) => "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    /// <summary>Calls a desktop portal (Flatpak's way to reach the desktop from the sandbox) with gdbus,
    /// which every Flatpak runtime has. Each argument is in GVariant text format.</summary>
    public static void Portal(string method, params string[] args) =>
        Run("gdbus", new[] { "call", "--session", "--dest", "org.freedesktop.portal.Desktop",
            "--object-path", "/org/freedesktop/portal/desktop", "--method", method }.Concat(args).ToArray());

    [StructLayout(LayoutKind.Sequential)]
    struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }

    [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    static void Flash(IntPtr hwnd)
    {
        try
        {
            var f = new FLASHWINFO { cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(), hwnd = hwnd, dwFlags = 3 | 12, uCount = 5 }; // ALL | TIMERNOFG
            FlashWindowEx(ref f);
        }
        catch { }
    }
}
