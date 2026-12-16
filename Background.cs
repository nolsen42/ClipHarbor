using System.IO.Pipes;
using System.Text;

namespace ClipHarbor;

/// <summary>Makes sure only one ClipHarbor runs per user and data folder. Claims an exclusive lock before
/// loading state; starting it again waits for the owner's pipe to come up, hands the links (or a "show the
/// window" request) to the copy that's already running, then exits.</summary>
public static class SingleInstance
{
    static readonly object Sync = new();
    static FileStream? _lock;
    static CancellationTokenSource? _listenCts;
    static Action<string[]>? _onMessage;
    static readonly List<string[]> Pending = new();

    static string SanitizedUser
    {
        get
        {
            var user = new string(Environment.UserName.Where(char.IsLetterOrDigit).ToArray());
            return user.Length > 0 ? user : "user";
        }
    }

    static string DefaultDataDir => Platform.IsMac
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "ClipHarbor")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ClipHarbor");

    static string NormalizePath(string path)
    {
        try { path = Path.GetFullPath(path); } catch { }
        path = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return Platform.IsLinux ? path : path.ToLowerInvariant();
    }

    static string LockPath => Path.Combine(Platform.DataDir, $".instance-{SanitizedUser}.lock");
    /// <summary>Written (with the pid) by the copy holding the lock once it starts quitting, so a new launch
    /// knows to wait for it rather than give up. The lock file itself can't be read while it's held.</summary>
    static string QuittingPath => Path.Combine(Platform.DataDir, $".instance-{SanitizedUser}.quitting");
    const int QuittingWaitMs = 120_000;

    static void MarkQuitting()
    {
        try { File.WriteAllText(QuittingPath, Environment.ProcessId.ToString()); } catch { }
    }

    static void ClearQuitting(bool onlyIfOurs)
    {
        try
        {
            if (onlyIfOurs && (!File.Exists(QuittingPath) || File.ReadAllText(QuittingPath).Trim() != Environment.ProcessId.ToString())) return;
            File.Delete(QuittingPath);
        }
        catch { }
    }

    /// <summary>True when the copy holding the lock said it's quitting and is still running.</summary>
    static bool HolderIsQuitting()
    {
        try
        {
            if (!int.TryParse(File.ReadAllText(QuittingPath).Trim(), out var pid) || pid == Environment.ProcessId) return false;
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }

    static string FormatPipeName(string suffix)
    {
        var name = "ClipHarbor-" + SanitizedUser + suffix;
        // In a Flatpak each start may get its own /tmp, where the pipe usually lives; this folder is
        // shared by every copy of the app.
        if (Platform.IsFlatpak && Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } run
            && Environment.GetEnvironmentVariable("FLATPAK_ID") is { Length: > 0 } id && Directory.Exists(Path.Combine(run, "app", id)))
            return Path.Combine(run, "app", id, name);
        return name;
    }

    static string HashSuffix(string s) =>
        "-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..12];

    static string PipeName
    {
        get
        {
            var dataDir = Environment.GetEnvironmentVariable("CLIPHARBOR_DATA_DIR");
            var norm = string.IsNullOrEmpty(dataDir) ? "" : NormalizePath(dataDir);
            // A separate data folder (used for testing) is a separate app.
            // (string.GetHashCode differs between runs, so use a fixed checksum.)
            var suffix = norm.Length == 0 || norm == NormalizePath(DefaultDataDir) ? "" : HashSuffix(norm);
            return FormatPipeName(suffix);
        }
    }

    /// <summary>1.9 hashed CLIPHARBOR_DATA_DIR verbatim (without normalizing case, trailing slashes, or default-dir).
    /// Returns that pipe name only when it differs from <see cref="PipeName"/>.</summary>
    static string? LegacyPipeName
    {
        get
        {
            var dataDir = Environment.GetEnvironmentVariable("CLIPHARBOR_DATA_DIR");
            if (string.IsNullOrEmpty(dataDir)) return null;
            var legacy = FormatPipeName(HashSuffix(dataDir));
            return string.Equals(legacy, PipeName, StringComparison.Ordinal) ? null : legacy;
        }
    }

    public const string Show = "--show";

    enum LockResult { Acquired, Busy, Unavailable }

    static LockResult TryAcquireLock()
    {
        lock (Sync)
        {
            if (_lock != null) return LockResult.Acquired;
            string path;
            try { path = LockPath; }
            catch { return LockResult.Unavailable; }
            try
            {
                // Kept open until process exit (and never unlinked) so Windows and Unix flock() both enforce
                // mutual exclusion across simultaneous cold starts and release automatically on crash.
                _lock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return LockResult.Acquired;
            }
            catch (IOException) { return LockResult.Busy; }
            catch { return LockResult.Unavailable; }
        }
    }

    static bool FinishAcquire(IList<string> messages)
    {
        // Older versions (e.g. 1.9) listen on the handoff pipe without holding the new lock file,
        // and hashed CLIPHARBOR_DATA_DIR verbatim. Check for a legacy listener while holding the lock
        // and before starting our own server; if the handoff succeeds, release the lock and exit.
        if (TryHandOff(messages, 150) || (LegacyPipeName is { } legacy && TryHandOffTo(legacy, messages, 150)))
        {
            Release();
            return false;
        }
        ClearQuitting(onlyIfOurs: false); // left by a copy that has gone now that we hold the lock
        StartServer();
        return true;
    }

    /// <summary>Claims the per-user, per-data-directory lock and starts accepting hand-offs right away.
    /// Returns true when this copy owns the lock and should start; returns false when another copy already
    /// owns it (after waiting for its pipe and handing off <paramref name="messages"/>).</summary>
    public static bool AcquireOrHandOff(IEnumerable<string> messages, int waitMs = 15_000)
    {
        var list = messages as IList<string> ?? messages.ToList();
        var first = TryAcquireLock();
        if (first == LockResult.Acquired) return FinishAcquire(list);
        if (first == LockResult.Unavailable)
            return !(TryHandOff(list) || (LegacyPipeName is { } legacy && TryHandOffTo(legacy, list, 400)));

        // Another copy holds the lock — it may still be starting up and hasn't bound its pipe yet.
        var start = Environment.TickCount64;
        var deadline = start + waitMs;
        while (true)
        {
            if (TryHandOff(list, 250)) return false;
            var retry = TryAcquireLock();
            if (retry == LockResult.Acquired) return FinishAcquire(list);
            if (retry == LockResult.Unavailable)
                return !(TryHandOff(list) || (LegacyPipeName is { } legacy && TryHandOffTo(legacy, list, 400)));
            if (Environment.TickCount64 >= deadline)
            {
                // A copy that's shutting down (finishing downloads' cleanup, a slow disk) can take longer than
                // the usual wait; give it more time instead of exiting without showing anything.
                if (Environment.TickCount64 - start < QuittingWaitMs && HolderIsQuitting()) deadline = Math.Min(start + QuittingWaitMs, Environment.TickCount64 + 1000);
                else return false;
            }
            Thread.Sleep(100);
        }
    }

    /// <summary>True when another copy is running and took the message, so this one should exit.</summary>
    public static bool TryHandOff(IEnumerable<string> messages, int timeoutMs = 400) =>
        TryHandOffTo(PipeName, messages, timeoutMs);

    static bool TryHandOffTo(string pipeName, IEnumerable<string> messages, int timeoutMs)
    {
        try
        {
            using var c = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
            c.Connect(timeoutMs);
            using var w = new StreamWriter(c, new UTF8Encoding(false));
            w.Write(string.Join("\n", messages));
            w.Flush();
            return true;
        }
        catch { return false; }
    }

    /// <summary>Listens for later starts of the app and delivers any messages that arrived while starting up.
    /// Each message arrives as a list of lines.</summary>
    public static void Listen(Action<string[]> onMessage)
    {
        List<string[]> queued;
        lock (Sync)
        {
            _onMessage = onMessage;
            queued = Pending.Count > 0 ? new List<string[]>(Pending) : new List<string[]>();
            Pending.Clear();
        }
        StartServer();
        foreach (var msg in queued) onMessage(msg);
    }

    /// <summary>Stops accepting new hand-offs (call when quitting so a new launch doesn't hand off into a closing copy).</summary>
    public static void StopListening()
    {
        CancellationTokenSource? cts;
        lock (Sync)
        {
            if (_lock != null && _listenCts != null) MarkQuitting();
            cts = _listenCts;
            _listenCts = null;
            _onMessage = null;
            Pending.Clear();
        }
        if (cts != null) try { cts.Cancel(); } catch { }
    }

    /// <summary>Stops listening and releases the single-instance lock on shutdown.</summary>
    public static void Release()
    {
        StopListening();
        FileStream? fs;
        lock (Sync)
        {
            fs = _lock;
            _lock = null;
        }
        try { fs?.Dispose(); } catch { }
        if (fs != null) ClearQuitting(onlyIfOurs: true);
    }

    static void StartServer()
    {
        CancellationTokenSource cts;
        lock (Sync)
        {
            if (_listenCts != null) return;
            cts = _listenCts = new CancellationTokenSource();
        }
        var ct = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        using var server = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                        await server.WaitForConnectionAsync(ct);
                        using var r = new StreamReader(server, Encoding.UTF8);
                        var text = await r.ReadToEndAsync(ct);
                        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                        Action<string[]>? handler;
                        lock (Sync)
                        {
                            if (ct.IsCancellationRequested) break;
                            handler = _onMessage;
                            if (handler == null) Pending.Add(lines);
                        }
                        handler?.Invoke(lines);
                    }
                    catch (OperationCanceledException) { break; }
                    catch
                    {
                        // Couldn't listen (e.g. a leftover from a crash on macOS/Linux): try again later, the app works without it.
                        try { await Task.Delay(5000, ct); } catch (OperationCanceledException) { break; }
                    }
                }
            }
            finally { cts.Dispose(); }
        });
    }
}

/// <summary>Starting ClipHarbor (hidden, in the tray) when the person signs in to their computer.</summary>
public static class StartAtLogin
{
    public const string Flag = "--background";
    const string Name = "ClipHarbor";

    static string Exe => Platform.AppPath ??Path.Combine(AppContext.BaseDirectory, Platform.Exe("ClipHarbor"));
    static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    static string MacAgent => Path.Combine(Home, "Library", "LaunchAgents", "io.github.clipharbor.plist");
    static string LinuxAutostart => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Home, ".config"), "autostart", "clipharbor.desktop");

    /// <summary>Turns starting at sign-in on or off. Also refreshes the entry if the app was moved. Returns false if it failed.</summary>
    public static bool Set(bool on)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
                if (on) key.SetValue(Name, $"\"{Exe}\" {Flag}");
                else if (key.GetValue(Name) != null) key.DeleteValue(Name);
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (on)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(MacAgent)!);
                    File.WriteAllText(MacAgent, $"""
                        <?xml version="1.0" encoding="UTF-8"?>
                        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                        <plist version="1.0">
                        <dict>
                          <key>Label</key><string>io.github.clipharbor</string>
                          <key>ProgramArguments</key>
                          <array><string>{System.Security.SecurityElement.Escape(Exe)}</string><string>{Flag}</string></array>
                          <key>RunAtLoad</key><true/>
                        </dict>
                        </plist>
                        """);
                }
                else if (File.Exists(MacAgent)) File.Delete(MacAgent);
            }
            else if (Platform.IsFlatpak)
            {
                // The sandbox can't write the autostart folder; the Background portal makes the entry
                // (and may ask the person once). "clipharbor" is the command the Flatpak puts in /app/bin.
                Platform.Portal("org.freedesktop.portal.Background.RequestBackground", "''",
                    $"{{'reason': <{Platform.GText("Check subscriptions and finish downloads from the tray")}>, " +
                    $"'autostart': <{(on ? "true" : "false")}>, 'commandline': <['clipharbor', '{Flag}']>, 'dbus-activatable': <false>}}");
            }
            else
            {
                if (on)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LinuxAutostart)!);
                    // A snap's program folder changes with every version, so its entry names the command;
                    // snapd starts it at sign-in from the snap's own autostart folder (XDG_CONFIG_HOME there).
                    var exec = Platform.IsSnap ? "clipharbor" : $"\"{Exe.Replace("\"", "\\\"")}\"";
                    File.WriteAllText(LinuxAutostart,
                        "[Desktop Entry]\nType=Application\nName=ClipHarbor\nComment=Video and audio downloader\n" +
                        $"Exec={exec} {Flag}\nTerminal=false\nX-GNOME-Autostart-enabled=true\n");
                }
                else if (File.Exists(LinuxAutostart)) File.Delete(LinuxAutostart);
            }
            return true;
        }
        catch { return false; }
    }
}
