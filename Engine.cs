using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClipHarbor;

public enum AudioFallbackKind { None, PublicFormats, CookieReadFailed, MissingJsRuntime }

/// <summary>Result of looking at a link before downloading.</summary>
public class LinkInfo
{
    public string Url = "";
    public string Title = "";
    public string Uploader = "";
    public string Thumbnail = "";
    public double Duration;
    public bool IsPlaylist;
    public bool IsDirectFile;
    /// <summary>The site only answered with the browser sign-in.</summary>
    public bool NeedsSignIn;
    /// <summary>Set when YouTube Premium audio couldn't use browser sign-in and fell back to public formats.</summary>
    public AudioFallbackKind AudioFallback;
    public long DirectSize;
    /// <summary>The qualities to offer, best first: what to ask for (1080), each getting a different picture size.</summary>
    public List<int> Heights = new();
    public Dictionary<int, long> SizeByHeight = new();
    readonly Dictionary<int, int> _names = new();

    /// <summary>What to call an offered quality: usually itself, but 540 when asking for 720 gets 960x540.</summary>
    public int NameOf(int quality) => _names.GetValueOrDefault(quality, quality);

    /// <summary>Works out which qualities to offer from the picture sizes the site has (and their size in bytes, if known).</summary>
    public void OfferQualities(Dictionary<(int width, int height), long> sizes, bool youTube)
    {
        var offered = new HashSet<(int, int)>();
        foreach (var q in DownloadOptions.StandardHeights) // smallest first: the lowest choice that gets a size stands for it
        {
            if (DownloadOptions.PickSize(sizes.Keys, q, youTube) is not { } pick || !offered.Add(pick)) continue;
            int name = DownloadOptions.NamedHeight(pick.width, pick.height, youTube);
            if (name < 144) continue;
            Heights.Insert(0, q);
            _names[q] = name;
            if (sizes[pick] > 0) SizeByHeight[q] = sizes[pick];
        }
    }
    public long AudioSize;
    /// <summary>Highest reported audio bitrate (kbps) per codec (e.g. "AAC" -> 256, "Opus" -> 135).</summary>
    public readonly Dictionary<string, double> AudioBitrateByCodec = new(StringComparer.Ordinal);

    public string AvailableAudioText()
    {
        if (IsDirectFile || IsPlaylist) return "";
        var summary = AudioFormatSummary();
        var note = AudioFallback switch
        {
            AudioFallbackKind.MissingJsRuntime => Lang.T(Engine.MissingJsRuntimeNote(fatal: false)),
            AudioFallbackKind.PublicFormats => Lang.T("YouTube returned no usable signed-in formats — using public audio."),
            AudioFallbackKind.CookieReadFailed => Lang.T("Couldn't read browser sign-in — using public audio."),
            _ => "",
        };
        if (note.Length == 0) return summary;
        return summary.Length == 0 ? note : note + "  " + summary;
    }

    string AudioFormatSummary()
    {
        var best = AudioBitrateByCodec
            .Where(kv => kv.Value > 0)
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => $"{kv.Key} ~{Math.Round(kv.Value).ToString("0", CultureInfo.InvariantCulture)} kbps")
            .ToList();
        return best.Count == 0 ? "" : Lang.T("Best source audio: {0}", string.Join(" · ", best));
    }
    public List<string> SubtitleLangs = new();
    public List<string> AutoSubtitleLangs = new();
    public List<PlaylistEntry> Entries = new();
    /// <summary>How many entries the site listed, including any left out of <see cref="Entries"/> (no link).</summary>
    public int ListedCount;
}

public class PlaylistEntry
{
    public string Url { get; set; } = "";
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Uploader { get; set; } = "";
    public string Thumbnail { get; set; } = "";
    public double Duration { get; set; }
    /// <summary>Publish time (Unix seconds) when supplied by the extractor, or null when flat listings omit dates.</summary>
    public long? PublishedUnix { get; set; }
    public bool Selected { get; set; } = true;
}

/// <summary>Finds and drives the open-source download engine (yt-dlp) and ffmpeg.</summary>
public static class Engine
{
    public static AppSettings Settings = new();
    public static readonly HttpClient Http = CreateHttp();

    public static HttpClient CreateHttp(string? proxyOverride = null)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = true, Proxy = new SettingsProxy(proxyOverride), UseProxy = true };
        var h = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ClipHarbor/1.0");
        return h;
    }

    /// <summary>The proxy from Settings, read on every request so a change applies right away; the system's
    /// proxy when none is set. yt-dlp gets the same one through --proxy.</summary>
    sealed class SettingsProxy(string? proxyOverride = null) : IWebProxy
    {
        static readonly IWebProxy SystemProxy = HttpClient.DefaultProxy;

        /// <summary>The proxy Settings asks for: yt-dlp's "http://user:pass@host:port" or "socks5://host:port" form,
        /// or a bare "host:port", which means http.</summary>
        Uri? Configured()
        {
            var s = (proxyOverride ?? Settings.Proxy)?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            if (!s.Contains("://")) s = "http://" + s;
            return Uri.TryCreate(s, UriKind.Absolute, out var u) ? u : null;
        }

        static Uri WithoutUser(Uri u) => new UriBuilder(u) { UserName = "", Password = "" }.Uri;

        public Uri? GetProxy(Uri destination) =>
            Configured() is { } u ? WithoutUser(u) : SystemProxy.GetProxy(destination);

        public bool IsBypassed(Uri host) => Configured() == null && SystemProxy.IsBypassed(host);

        public ICredentials? Credentials
        {
            get
            {
                if (Configured() is not { } u) return SystemProxy.Credentials;
                if (u.UserInfo.Length == 0) return null;
                var parts = u.UserInfo.Split(':', 2);
                return new NetworkCredential(Uri.UnescapeDataString(parts[0]), parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "");
            }
            set { }
        }
    }

    public static string ToolsDir => Platform.ToolsDir;

    static IEnumerable<string> FindToolCandidates(string name)
    {
        var exe = Platform.Exe(name);
        var seen = new HashSet<string>(Platform.IsLinux ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var dir in new[] { ToolsDir, AppContext.BaseDirectory })
        {
            var p = Path.Combine(dir, exe);
            if (File.Exists(p) && seen.Add(p)) yield return p;
        }
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Concat(Platform.ExtraToolDirs()))
        {
            string? p = null;
            try { var cand = Path.Combine(dir.Trim('"'), exe); if (File.Exists(cand)) p = Path.GetFullPath(cand); } catch { }
            if (p != null && seen.Add(p)) yield return p;
        }
    }

    static string? FindTool(string name, string configured)
    {
        // When the user explicitly entered a custom path, honor it strictly rather than silently
        // falling back to a bundled/PATH copy (e.g. so a typo doesn't update the wrong engine).
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var custom = configured.Trim();
            return File.Exists(custom) ? Path.GetFullPath(custom) : null;
        }
        return FindToolCandidates(name).FirstOrDefault();
    }

    // Looking for the tools means checking many folders, and the status bar asks several times a second,
    // so the answer is remembered for a few seconds (and forgotten right after installing).
    static readonly object ToolLock = new();
    static string? _ytDlp, _ffmpeg, _deno, _node, _ytConfigured, _ffConfigured;
    static DateTime _toolsFound = DateTime.MinValue;
    static DateTime _jsFound = DateTime.MinValue;
    static readonly Version MinDenoVersion = new(2, 3, 0);
    static readonly Version MinNodeVersion = new(22, 0, 0);
    static readonly Dictionary<string, (DateTime mtime, long len, bool ok)> JsRuntimeCache = new(StringComparer.Ordinal);

    static void FindTools()
    {
        lock (ToolLock)
        {
            if (DateTime.UtcNow - _toolsFound < TimeSpan.FromSeconds(5) && _ytConfigured == Settings.EnginePath && _ffConfigured == Settings.FfmpegPath) return;
            _ytConfigured = Settings.EnginePath; _ffConfigured = Settings.FfmpegPath;
            _ytDlp = FindTool("yt-dlp", _ytConfigured);
            _ffmpeg = FindTool("ffmpeg", _ffConfigured);
            _toolsFound = DateTime.UtcNow;
        }
    }

    // Checking a Deno/Node.js copy means starting it ("--version"), which can take a second or two the first
    // time. The window's thread never waits for that: it uses the answer found last and the search runs in the
    // background. EnsureJsRuntimesAsync waits for a fresh answer where it matters (before reading a link,
    // after installing). _jsGen changes when the tools are forgotten, so an older search can't overwrite a newer one.
    static Task? _jsProbe;
    static int _jsGen, _jsProbeGen;

    static bool OnUiThread
    {
        get { try { return Avalonia.Threading.Dispatcher.UIThread.CheckAccess(); } catch { return false; } }
    }

    static void FindJsRuntimes()
    {
        int gen;
        lock (ToolLock)
        {
            if (DateTime.UtcNow - _jsFound < TimeSpan.FromSeconds(5)) return;
            if (OnUiThread) { StartJsProbeLocked(); return; }
            gen = _jsGen;
        }
        ProbeJsRuntimes(gen);
    }

    /// <summary>Call with ToolLock held.</summary>
    static Task StartJsProbeLocked()
    {
        if (_jsProbe is { IsCompleted: false } running && _jsProbeGen == _jsGen) return running;
        int gen = _jsProbeGen = _jsGen;
        return _jsProbe = Task.Run(() => ProbeJsRuntimes(gen));
    }

    static void ProbeJsRuntimes(int gen)
    {
        var deno = FindToolCandidates("deno").FirstOrDefault(p => IsUsableJsRuntime(p, isDeno: true));
        var node = FindToolCandidates("node").FirstOrDefault(p => IsUsableJsRuntime(p, isDeno: false));
        lock (ToolLock)
        {
            if (gen != _jsGen) return; // the tools changed meanwhile (an install): a newer search answers
            _deno = deno;
            _node = node;
            _jsFound = DateTime.UtcNow;
        }
    }

    /// <summary>Waits until Deno/Node.js have been looked for recently, without blocking the window.</summary>
    public static async Task EnsureJsRuntimesAsync(CancellationToken ct = default)
    {
        if (Runner != null) return;
        // A search that was running when the tools were forgotten throws its answer away, so wait again
        // until a search of the current generation has answered.
        while (true)
        {
            Task probe;
            lock (ToolLock)
            {
                if (DateTime.UtcNow - _jsFound < TimeSpan.FromSeconds(5)) return;
                probe = StartJsProbeLocked();
            }
            await probe.WaitAsync(ct);
        }
    }

    /// <summary>Verifies a Deno (>= 2.3) or Node.js (>= 22.0) binary can actually run and meets yt-dlp's
    /// minimum version requirement. Cached by file timestamp and size so each binary is probed at most once.</summary>
    static bool IsUsableJsRuntime(string path, bool isDeno)
    {
        FileInfo fi;
        try { fi = new FileInfo(path); if (!fi.Exists || fi.Length == 0) return false; }
        catch { return false; }

        var key = (isDeno ? "d:" : "n:") + path;
        lock (ToolLock)
        {
            if (JsRuntimeCache.TryGetValue(key, out var cached) && cached.mtime == fi.LastWriteTimeUtc && cached.len == fi.Length)
                return cached.ok;
        }

        bool ok = false;
        try
        {
            var psi = new ProcessStartInfo(path)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("--version");
            using var p = Process.Start(psi);
            if (p != null)
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                if (p.WaitForExit(2000))
                {
                    if (p.ExitCode == 0)
                    {
                        var text = (outTask.Wait(500) ? outTask.Result : "") + "\n" + (errTask.Wait(500) ? errTask.Result : "");
                        ok = MeetsJsRuntimeVersion(text, isDeno);
                    }
                }
                else
                {
                    try { p.Kill(true); } catch { }
                }
            }
        }
        catch { ok = false; }

        lock (ToolLock) JsRuntimeCache[key] = (fi.LastWriteTimeUtc, fi.Length, ok);
        return ok;
    }

    public static bool MeetsJsRuntimeVersion(string versionOutput, bool isDeno)
    {
        if (string.IsNullOrWhiteSpace(versionOutput)) return false;
        var m = isDeno
            ? Regex.Match(versionOutput, @"\bdeno\s+(\d+\.\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)
            : Regex.Match(versionOutput.Trim(), @"^v?(\d+\.\d+(?:\.\d+)?)", RegexOptions.Multiline);
        return m.Success && Version.TryParse(m.Groups[1].Value, out var v) && v >= (isDeno ? MinDenoVersion : MinNodeVersion);
    }

    static volatile bool _jsRuntimesUnsupported, _pluginDirsUnsupported;

    public static void ForgetTools()
    {
        lock (ToolLock)
        {
            _toolsFound = DateTime.MinValue;
            _jsFound = DateTime.MinValue;
            _jsGen++;
            JsRuntimeCache.Clear();
            _jsRuntimesUnsupported = _pluginDirsUnsupported = false;
            _hwProbedPath = null;
            _hwEncoder = null;
        }
    }

    /// <summary>Actionable message when no supported Deno (>= 2.3) or Node.js (>= 22) runtime is available.</summary>
    public static string MissingJsRuntimeNote(bool fatal) => Platform.IsFlatpak
        ? (fatal
            ? "YouTube sign-in needs Deno 2.3+ or Node.js 22+ available in this Flatpak environment."
            : "YouTube sign-in needs Deno 2.3+ or Node.js 22+ available in this Flatpak environment — using public audio.")
        : (fatal
            ? "YouTube sign-in needs the Deno helper. Open Settings → Engine & About to install it."
            : "YouTube sign-in needs the Deno helper (Settings → Engine & About) — using public audio.");

    public static string? YtDlp { get { if (Runner != null) return null; FindTools(); return _ytDlp; } }
    public static string? Ffmpeg { get { if (Runner != null) return Runner.FfmpegPath; FindTools(); return _ffmpeg; } }
    /// <summary>Usable Deno (>= 2.3) runtime discovered in ToolsDir or PATH for yt-dlp's YouTube JS challenges.</summary>
    public static string? Deno { get { if (Runner != null) return null; FindJsRuntimes(); return _deno; } }
    /// <summary>Usable Node.js (>= 22.0) runtime discovered on PATH, used as a fallback if Deno is absent.</summary>
    public static string? Node { get { if (Runner != null) return null; FindJsRuntimes(); return _node; } }
    /// <summary>Whether yt-dlp has a usable JavaScript runtime (Deno >= 2.3 or Node.js >= 22.0) available.</summary>
    public static bool HasJsRuntime => Runner != null || Deno != null || Node != null;
    /// <summary>Resolves yt-dlp using an explicit custom path override (or the saved setting when null).</summary>
    public static string? ResolveYtDlp(string? configuredOverride) =>
        configuredOverride == null ? YtDlp : Runner != null ? null : FindTool("yt-dlp", configuredOverride.Trim());
    /// <summary>Resolves ffmpeg using an explicit custom path override (or the saved setting when null).</summary>
    public static string? ResolveFfmpeg(string? configuredOverride) =>
        configuredOverride == null ? Ffmpeg : Runner != null ? Runner.FfmpegPath : FindTool("ffmpeg", configuredOverride.Trim());
    public static bool HasEngine => Runner != null || YtDlp != null;
    /// <summary>Whether yt-dlp can use ffmpeg (joining video and sound, converting, cutting).</summary>
    public static bool HasFfmpeg => Runner != null || Ffmpeg != null;
    /// <summary>True when Settings specifies a custom yt-dlp path that does not exist on disk.</summary>
    public static bool MissingCustomEngine => Runner == null && !string.IsNullOrWhiteSpace(Settings.EnginePath) && YtDlp == null;

    /// <summary>Set where yt-dlp can't be started as a program (Android, where youtubedl-android runs it).
    /// Everything else (options, progress, errors) works the same.</summary>
    public static IYtDlpRunner? Runner;

    static readonly string[] DirectExt = { ".mp4", ".mkv", ".webm", ".mov", ".avi", ".m4v", ".mp3", ".m4a", ".ogg", ".opus", ".wav", ".flac", ".aac", ".flv", ".wmv", ".3gp", ".gif" };

    public static bool IsMediaExt(string ext) => DirectExt.Contains(ext.ToLowerInvariant());

    /// <summary>Some sites show a file inside their own viewer page (e.g. reddit.com/media?url=...).
    /// Returns the address of the file itself so it can be downloaded directly.</summary>
    public static string Unwrap(string url)
    {
        try
        {
            var u = new Uri(url.Trim());
            var host = u.Host.ToLowerInvariant();
            bool redditViewer = (host == "reddit.com" || host.EndsWith(".reddit.com")) && u.AbsolutePath.TrimEnd('/') == "/media";
            if (redditViewer)
            {
                foreach (var part in u.Query.TrimStart('?').Split('&'))
                {
                    var kv = part.Split('=', 2);
                    if (kv.Length == 2 && kv[0] == "url")
                    {
                        var inner = Uri.UnescapeDataString(kv[1].Replace('+', ' '));
                        if (IsUrl(inner)) return inner;
                    }
                }
            }
        }
        catch { }
        return url.Trim();
    }

    public static bool LooksDirect(string url)
    {
        try
        {
            var p = new Uri(url).AbsolutePath.ToLowerInvariant();
            return DirectExt.Any(p.EndsWith);
        }
        catch { return false; }
    }

    static readonly Regex UrlRx = new(@"https?://[^\s""<>]+", RegexOptions.IgnoreCase);

    public static bool IsUrl(string s) =>
        Uri.TryCreate(s.Trim(), UriKind.Absolute, out var u)
        && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
        && !string.IsNullOrWhiteSpace(u.Host)
        && !u.Host.StartsWith('.') && !u.Host.EndsWith('.');

    /// <summary>Extracts distinct valid http/https URLs from arbitrary text. Complete standalone URLs
    /// (single-line or one per line) are preserved verbatim; prose cleanup only runs on surrounding text.</summary>
    public static List<string> ExtractUrls(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new();
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string u) { if (IsUrl(u) && seen.Add(u)) result.Add(u); }

        foreach (var rawLine in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (!line.Any(char.IsWhiteSpace) && IsUrl(line))
            {
                Add(line);
                continue;
            }
            foreach (Match m in UrlRx.Matches(line))
                Add(CleanUrl(m.Value));
        }
        return result;
    }

    static string CleanUrl(string raw)
    {
        raw = raw.TrimEnd('.', ',', ';', '!', '?', '\'');
        while (raw.EndsWith(')') && raw.Count(c => c == ')') > raw.Count(c => c == '(')) raw = raw[..^1];
        while (raw.EndsWith(']') && raw.Count(c => c == ']') > raw.Count(c => c == '[')) raw = raw[..^1];
        return raw.TrimEnd('.', ',', ';', '!', '?', '\'');
    }

    // ---------- process helpers ----------

    static int _pluginsWritten;

    static string PluginsDir => Path.Combine(ToolsDir, "yt-dlp-plugins");

    /// <summary>Puts ClipHarbor's yt-dlp plugins (assets/yt-dlp-plugins: videos and GIFs in Reddit comments) in the
    /// tools folder. ClipHarbor's own yt-dlp finds them there by itself (next to the program); any other one (the
    /// snap's or Flatpak's own, a system install) is pointed to them with --plugin-dirs (CommonArgs). Written once
    /// per start, and only when the file changed.</summary>
    static void EnsurePlugins()
    {
        if (Runner != null || Interlocked.Exchange(ref _pluginsWritten, 1) == 1) return;
        try
        {
            var asm = typeof(Engine).Assembly;
            var dir = Path.Combine(PluginsDir, "clipharbor", "yt_dlp_plugins", "extractor");
            foreach (var res in asm.GetManifestResourceNames().Where(n => n.StartsWith("ClipHarbor.plugins.", StringComparison.Ordinal)))
            {
                using var s = asm.GetManifestResourceStream(res)!;
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                var bytes = ms.ToArray();
                var target = Path.Combine(dir, res["ClipHarbor.plugins.".Length..]);
                if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) continue;
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(target + ".part", bytes);
                File.Move(target + ".part", target, true);
            }
        }
        catch { Interlocked.Exchange(ref _pluginsWritten, 0); } // try again next time
    }

    static ProcessStartInfo Psi(string exe, IEnumerable<string> args)
    {
        if (Path.GetFileName(exe).StartsWith("yt-dlp", StringComparison.Ordinal)) EnsurePlugins();
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        if (Runner != null) foreach (var (k, v) in Runner.FfmpegEnvironment) psi.Environment[k] = v;
        else if ((Deno ?? Node) is { } jsTool && Path.GetDirectoryName(jsTool) is { Length: > 0 } jsDir)
        {
            // Place the validated runtime's directory first on PATH so yt-dlp finds it ahead of any older
            // or unusable copy earlier on PATH (and discovers ClipHarbor's bundled Deno automatically).
            var cur = (psi.Environment.TryGetValue("PATH", out var p) ? p : null) ?? Environment.GetEnvironmentVariable("PATH") ?? "";
            var cmp = Platform.IsLinux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var normDir = jsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parts = cur.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            bool alreadyFirst = parts.Length > 0
                && parts[0].Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Equals(normDir, cmp);
            if (!alreadyFirst)
            {
                var rest = parts.Where(d => !d.Trim('"').TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Equals(normDir, cmp));
                psi.Environment["PATH"] = string.Join(Path.PathSeparator, new[] { jsDir }.Concat(rest));
            }
        }
        // A snap's HOME is its own folder, but yt-dlp looks for the browsers' sign-in under the real one
        // (~/.mozilla, ~/snap/firefox, ~/.config/google-chrome…). Its cache stays in the snap's folder.
        if (Platform.IsSnap && Path.GetFileName(exe).StartsWith("yt-dlp", StringComparison.Ordinal) && Platform.RealHome is { Length: > 0 } real)
        {
            var cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } c ? c
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache");
            psi.Environment["XDG_CACHE_HOME"] = cache;
            psi.Environment["HOME"] = real;
            psi.Environment.Remove("XDG_CONFIG_HOME");
        }
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    static bool BrowserChosen => !string.IsNullOrWhiteSpace(Settings.CookiesBrowser);

    internal static bool IsYouTubeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && (uri.Host is "youtube.com" or "youtu.be" or "youtube-nocookie.com"
            || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase));

    static bool IsMusicYouTubeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for YouTube channels and playlists whose --flat-playlist listing does not fetch audio formats.</summary>
    static bool IsYouTubeListingUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsYouTubeUrl(url)) return false;
        var path = uri.AbsolutePath;
        if (path.StartsWith("/playlist", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/@", StringComparison.Ordinal)
            || path.StartsWith("/channel/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/c/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/user/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/browse/", StringComparison.OrdinalIgnoreCase))
            return true;
        // WithoutMix already stripped Mix lists (list=RD...); any remaining list= is a real playlist.
        var q = uri.Query.TrimStart('?');
        return q.Split('&').Any(p => p.StartsWith("list=", StringComparison.OrdinalIgnoreCase) && p.Length > 5);
    }

    static bool UsePremiumAudio(string url) =>
        Settings.UseYouTubePremiumAudio && BrowserChosen && IsYouTubeUrl(url);

    /// <summary>Options used on every run. The browser sign-in is only added when asked for, because reading
    /// it can fail (locked browsers) and most links don't need it.</summary>
    static List<string> CommonArgs(bool signIn = false)
    {
        var a = new List<string> { "--encoding", "utf-8", "--no-warnings" };
        a.AddRange(ProxyArgs());
        if (signIn && BrowserChosen) { a.Add("--cookies-from-browser"); a.Add(CookieBrowser()); }
        // (youtubedl-android passes its own ffmpeg to yt-dlp.)
        var ff = Runner == null ? Ffmpeg : null;
        if (ff != null) { a.Add("--ffmpeg-location"); a.Add(Path.GetDirectoryName(ff)!); }
        // Pass the exact validated JS runtime executable on every desktop yt-dlp invocation so Node 22+
        // (which is opt-in in yt-dlp) and Deno 2.3+ work on ordinary downloads, retries, and Premium audio alike.
        if (Runner == null && !_jsRuntimesUnsupported)
        {
            if (Deno is { } deno) { a.Add("--js-runtimes"); a.Add("deno:" + deno); }
            else if (Node is { } node) { a.Add("--js-runtimes"); a.Add("node:" + node); }
        }
        // ClipHarbor's plugins, for a yt-dlp that isn't ClipHarbor's own copy (that one finds them by itself;
        // loading them twice does no harm). yt-dlp older than 2025 has no --plugin-dirs and is run without it.
        if (Runner == null && !_pluginDirsUnsupported) { a.Add("--plugin-dirs"); a.Add(PluginsDir); }
        return a;
    }

    /// <summary>The browser for --cookies-from-browser. Ubuntu's Chromium is a snap that keeps its profile under
    /// ~/snap/chromium, where yt-dlp doesn't look, so that folder is named when it's the one there is.</summary>
    static string CookieBrowser()
    {
        var b = Settings.CookiesBrowser.Trim().ToLowerInvariant();
        if (b == "chromium" && Platform.IsLinux)
        {
            var snapProfile = Path.Combine(Platform.RealHome, "snap", "chromium", "common", "chromium");
            if (!Directory.Exists(Path.Combine(Platform.RealHome, ".config", "chromium")) && Directory.Exists(snapProfile))
                return "chromium:" + snapProfile;
        }
        return b;
    }

    /// <summary>An option this yt-dlp is too old for: it stops with "no such option" before doing anything.</summary>
    static string? UnsupportedOption(string stderr) =>
        stderr.Contains("no such option: --js-runtimes", StringComparison.OrdinalIgnoreCase) ? "--js-runtimes"
        : stderr.Contains("no such option: --plugin-dirs", StringComparison.OrdinalIgnoreCase) ? "--plugin-dirs"
        : null;

    /// <summary>Remembers not to pass <paramref name="option"/> again until the engine changes.</summary>
    static void MarkUnsupported(string option)
    {
        if (option == "--js-runtimes") _jsRuntimesUnsupported = true;
        else _pluginDirsUnsupported = true;
    }

    static List<string>? StripOption(IList<string> args, string option)
    {
        int i = args.IndexOf(option);
        if (i < 0) return null;
        var next = new List<string>(args.Count);
        for (int k = 0; k < args.Count; k++)
        {
            if (k == i) { if (k + 1 < args.Count) k++; continue; }
            next.Add(args[k]);
        }
        return next;
    }

    static List<string> ProxyArgs(string? proxyOverride = null)
    {
        var p = (proxyOverride ?? Settings.Proxy)?.Trim();
        return string.IsNullOrEmpty(p) ? new() : new() { "--proxy", p };
    }

    /// <summary>yt-dlp updating itself, through the proxy from Settings like everything else.</summary>
    static List<string> UpdateArgs(string? proxyOverride = null) => ProxyArgs(proxyOverride).Append("-U").ToList();

    static async Task<(int code, string stdout, string stderr)> RunProcessOnceAsync(string exe, IEnumerable<string> args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var p = Process.Start(Psi(exe, args))!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        // The token also goes to the reads, so a leftover program still holding the output can't keep a cancel waiting.
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await o, await e);
    }

    static async Task<(int code, string stdout, string stderr)> RunAsync(IEnumerable<string> args, CancellationToken ct, string? exeOverride = null)
    {
        if (Runner != null) return await Runner.RunAsync(args.ToList(), null, ct);
        var configured = exeOverride ?? Settings.EnginePath;
        var exe = (exeOverride != null ? FindTool("yt-dlp", exeOverride.Trim()) : YtDlp)
            ?? throw new InvalidOperationException(string.IsNullOrWhiteSpace(configured)
                ? "The download engine isn't installed yet."
                : "That engine file wasn't found. Check the path or clear it to find one automatically.");
        var argList = args as IList<string> ?? args.ToList();
        var res = await RunProcessOnceAsync(exe, argList, ct);
        // An older yt-dlp stops at the first option it doesn't know; there are two that may need leaving out.
        for (int tries = 0; tries < 2 && res.code != 0 && UnsupportedOption(res.stderr) is { } opt
            && StripOption(argList, opt) is { } stripped; tries++)
        {
            MarkUnsupported(opt);
            argList = stripped;
            res = await RunProcessOnceAsync(exe, argList, ct);
        }
        return res;
    }

    static string LastError(string stderr)
    {
        var lines = stderr.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var err = lines.LastOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) ?? lines.LastOrDefault() ?? "Unknown error";
        return err.StartsWith("ERROR:") ? err[6..].Trim() : err;
    }

    static string CleanError(string stderr, bool usedSignIn = false)
    {
        var err = LastError(stderr);
        var friendly = Friendly(err, usedSignIn);
        if (friendly != null) return friendly.Value.message;
        return err.Length > 300 ? err[..300] + "…" : err;
    }

    /// <summary>The error to throw for a failed engine run. Sign-in problems get their own type so the app can offer Settings.</summary>
    static Exception Fail(string stderr, bool usedSignIn)
    {
        var err = LastError(stderr);
        var friendly = Friendly(err, usedSignIn);
        if (friendly is { } f && f.problem != SignInProblem.None) return new SignInNeededException(f.message, f.problem);
        if (err.Contains("Requested format is not available", StringComparison.OrdinalIgnoreCase)
            || err.Contains("No video formats found", StringComparison.OrdinalIgnoreCase)
            || err.Contains("Only images are available for download", StringComparison.OrdinalIgnoreCase))
            return new FormatUnavailableException(CleanError(stderr, usedSignIn));
        return new InvalidOperationException(CleanError(stderr, usedSignIn));
    }

    static string BrowserName(string b) => b.Length == 0 ? "" : char.ToUpperInvariant(b[0]) + b[1..];

    /// <summary>Plain-language versions of the engine's most common problems.</summary>
    /// <param name="usedSignIn">Whether this run already used the browser sign-in.</param>
    public static (string message, SignInProblem problem)? Friendly(string err, bool usedSignIn = false)
    {
        var browser = (Settings.CookiesBrowser ?? "").Trim().ToLowerInvariant();
        bool chromeFamily = browser is "" or "chrome" or "edge" or "brave" or "opera" or "vivaldi" or "chromium";
        string tip = Platform.IsWindows && chromeFamily ? " On Windows, Firefox works best: Chrome and Edge lock their sign-ins away from other programs." : "";

        bool Has(string s) => err.Contains(s, StringComparison.OrdinalIgnoreCase);

        if ((Has("Could not copy") && Has("cookie database")) || Has("Failed to decrypt") || (Has("could not find") && Has("cookies database")))
            return ($"This link needs you to be signed in, but ClipHarbor couldn't read your sign-in from {BrowserName(browser)}. Close {BrowserName(browser)} completely and try again, or choose another browser in Settings.{tip}", SignInProblem.BrowserUnreadable);

        var site = SiteName(err);
        bool x = site == "X";
        bool xWantsSignIn = x && (Has("No video could be found") || Has("NSFW") || Has("age-restricted") || Has("log in") || Has("login"));
        // yt-dlp's own hints that signing in is the fix, on any site (Reddit, Instagram, YouTube, ...). Case is ignored.
        string[] signInWords =
        {
            "--cookies-from-browser", "--cookies", "authentication is required", "requires authentication", "login required",
            "log in to", "logged-in", "Sign in to confirm", "age-restricted", "Private video", "This playlist is private", "members-only", "This content isn't available to everyone",
        };
        bool siteWantsSignIn = signInWords.Any(Has);
        if (!xWantsSignIn && !siteWantsSignIn) return null;

        string where = site.Length > 0 ? site : "the site";
        string msg = usedSignIn
            ? (x ? $"X still didn't share a video for this post, even with your sign-in from {BrowserName(browser)}. Check that you're signed in to X there and that the post really has a video or GIF."
                 : $"{Cap(where)} still refused, even with your sign-in from {BrowserName(browser)}. Check that you're signed in to {where} there and allowed to see this video.")
            : (x ? $"X only shows this post to people who are signed in (it's probably marked sensitive). Turn on \"Use sign-in from browser\" in Settings and pick a browser where you're signed in to X.{tip}"
                 : $"{Cap(where)} only shares this video with people who are signed in. Turn on \"Use sign-in from browser\" in Settings and pick a browser where you're signed in to {where}.{tip}");
        return (msg, SignInProblem.SiteWantsSignIn);
    }

    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>The site's name from an engine message like "[Reddit] abc: ..." or "[youtube:tab] ...".</summary>
    static string SiteName(string err)
    {
        var m = System.Text.RegularExpressions.Regex.Match(err, @"^\[([^\]:]+)");
        if (!m.Success) return "";
        var key = m.Groups[1].Value;
        return key.ToLowerInvariant() switch
        {
            "twitter" => "X",
            "youtube" => "YouTube",
            "tiktok" => "TikTok",
            "instagram" => "Instagram",
            "facebook" => "Facebook",
            "reddit" => "Reddit",
            "twitch" or "twitch.tv" => "Twitch",
            "vimeo" => "Vimeo",
            "generic" => "",
            _ => key,
        };
    }

    sealed class FormatUnavailableException(string message) : InvalidOperationException(message);

    // Ask yt-dlp for its normal authenticated clients plus the Music client (JS runtime is passed by CommonArgs).
    static void AddPremiumClients(List<string> args)
    {
        args.AddRange(new[] { "--extractor-args", "youtube:player_client=default,web_music" });
    }

    static async Task<AudioFallbackKind> RunPremiumAsync(Func<bool, bool, Task> run, bool requiresSignIn, CancellationToken ct)
    {
        async Task<AudioFallbackKind> FallbackCookieError(SignInNeededException cookieErr)
        {
            // Browser cookie DB is locked/unreadable (e.g. open Chrome on Windows): fall back to public
            // formats for public videos; if the video actually requires sign-in, surface the cookie error.
            ct.ThrowIfCancellationRequested();
            try { await run(false, false); }
            catch (SignInNeededException) { throw cookieErr; }
            return AudioFallbackKind.CookieReadFailed;
        }
        try
        {
            await run(true, true);
            return AudioFallbackKind.None;
        }
        catch (SignInNeededException e) when (e.Problem == SignInProblem.BrowserUnreadable && !requiresSignIn)
        {
            return await FallbackCookieError(e);
        }
        catch (InvalidOperationException e) when (e is FormatUnavailableException
            || e.Message.Contains("no such option: --js-runtimes", StringComparison.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
        }
        try
        {
            await run(true, false);
            return AudioFallbackKind.None;
        }
        catch (SignInNeededException e) when (e.Problem == SignInProblem.BrowserUnreadable && !requiresSignIn)
        {
            return await FallbackCookieError(e);
        }
        catch (FormatUnavailableException) when (!requiresSignIn)
        {
            ct.ThrowIfCancellationRequested();
            try { await run(false, false); }
            catch (SignInNeededException e) when (e.Problem == SignInProblem.SiteWantsSignIn)
            {
                // Signed-out request proved this video actually requires sign-in, so don't tell the user
                // to turn on browser sign-in when it was already used.
                throw new InvalidOperationException(!HasJsRuntime
                    ? MissingJsRuntimeNote(fatal: true)
                    : "YouTube returned no usable formats for this signed-in video. Update the download engine in Settings and try again.");
            }
            catch (FormatUnavailableException e)
            {
                throw new InvalidOperationException(!HasJsRuntime
                    ? MissingJsRuntimeNote(fatal: true)
                    : "YouTube returned no matching media formats with or without browser sign-in. Update the download engine in Settings and try again.", e);
            }
            return !HasJsRuntime ? AudioFallbackKind.MissingJsRuntime : AudioFallbackKind.PublicFormats;
        }
    }

    // ---------- link analysis ----------

    /// <summary>
    /// A YouTube video opened from a Mix (list=RD…) is about that one video: a Mix is an endless,
    /// made-up-on-the-spot list, so drop it. Real playlists (list=PL…) are kept.
    /// </summary>
    public static string WithoutMix(string url)
    {
        try
        {
            var u = new Uri(url);
            var host = u.Host.ToLowerInvariant();
            if (!(host == "youtube.com" || host.EndsWith(".youtube.com"))) return url;
            var parts = u.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).ToList();
            bool hasVideo = parts.Any(p => p.StartsWith("v="));
            bool mix = parts.Any(p => p.StartsWith("list=RD", StringComparison.Ordinal));
            if (!hasVideo || !mix) return url;
            var keep = parts.Where(p => !p.StartsWith("list=") && !p.StartsWith("index=") && !p.StartsWith("start_radio=") && !p.StartsWith("pp=")).ToList();
            return new UriBuilder(u) { Query = string.Join("&", keep) }.Uri.AbsoluteUri;
        }
        catch { return url; }
    }

    /// <summary>Reddit's share links (reddit.com/r/sub/s/AbC123) only redirect to the post or comment. That's
    /// followed here, so the comment's own address reaches yt-dlp (and ClipHarbor's comment plugin).</summary>
    static async Task<string> ResolveShareLinkAsync(string url, CancellationToken ct)
    {
        try
        {
            var u = new Uri(url);
            var host = u.Host.ToLowerInvariant();
            if (!(host == "reddit.com" || host.EndsWith(".reddit.com"))
                || !Regex.IsMatch(u.AbsolutePath, @"^/(?:r|u|user)/[^/]+/s/[A-Za-z0-9]+/?$")) return url;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            using var req = new HttpRequestMessage(HttpMethod.Get, u);
            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            // Where the redirect led, without Reddit's share tracking (share_id, utm_…).
            if (res.RequestMessage?.RequestUri is { } to && to.AbsolutePath != u.AbsolutePath)
                return to.GetLeftPart(UriPartial.Path);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return url;
    }

    public static async Task<LinkInfo> AnalyzeAsync(string url, CancellationToken ct, int playlistLimit = 0, bool forListing = false)
    {
        url = WithoutMix(Unwrap(await ResolveShareLinkAsync(url.Trim(), ct)));
        if (!HasEngine || LooksDirect(url))
        {
            if (!HasEngine && !LooksDirect(url))
                throw new InvalidOperationException("ENGINE_MISSING");
            return await AnalyzeDirectAsync(url, ct);
        }
        await EnsureJsRuntimesAsync(ct);

        bool premiumAudio = !forListing && UsePremiumAudio(url) && !IsYouTubeListingUrl(url);
        string stdout = "";
        async Task ReadInfo(bool signIn, bool premiumClients)
        {
            var args = CommonArgs(signIn);
            args.AddRange(new[] { "-J", "--flat-playlist" });
            if (premiumClients) AddPremiumClients(args);
            if (premiumAudio) args.AddRange(new[] { "-f", "bv*+ba/b/ba/bv[vcodec!=images]" });
            if (playlistLimit > 0) { args.Add("--playlist-end"); args.Add(playlistLimit.ToString()); }
            args.Add(url);
            var (code, output, error) = await RunAsync(args, ct);
            ct.ThrowIfCancellationRequested();
            if (code != 0 || string.IsNullOrWhiteSpace(output)) throw Fail(error, signIn);
            stdout = output;
        }
        bool usedSignIn = false;
        var audioFallback = AudioFallbackKind.None;
        if (premiumAudio)
        {
            audioFallback = await RunPremiumAsync(ReadInfo, false, ct);
            usedSignIn = audioFallback == AudioFallbackKind.None;
        }
        else
        {
            try { await ReadInfo(false, false); }
            catch (SignInNeededException e) when (BrowserChosen && e.Problem == SignInProblem.SiteWantsSignIn && !ct.IsCancellationRequested)
            {
                await ReadInfo(true, false);
                usedSignIn = true;
            }
        }
        // Keep music.youtube.com URLs so yt-dlp's authenticated Music client can be used when downloading.
        bool musicUrl = IsMusicYouTubeUrl(url);

        using var doc = JsonDocument.Parse(stdout);
        var r = doc.RootElement;
        var info = new LinkInfo
        {
            NeedsSignIn = usedSignIn && !premiumAudio,
            AudioFallback = audioFallback,
            Url = !musicUrl && Str(r, "webpage_url") is { Length: > 0 } wu ? wu : url,
            Title = Str(r, "title"),
            Uploader = Str(r, "uploader") is { Length: > 0 } up ? up : Str(r, "channel"),
            Thumbnail = PickThumb(r),
            Duration = Num(r, "duration"),
        };
        if (Str(r, "_type") == "playlist" && r.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            info.IsPlaylist = true;
            info.ListedCount = entries.GetArrayLength();
            foreach (var e in entries.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var id = Str(e, "id");
                var eu = Str(e, "url");
                if (string.IsNullOrEmpty(eu)) eu = Str(e, "webpage_url");
                var ie = Str(e, "ie_key").ToLowerInvariant();
                if ((ie == "youtube" || (eu.Length == 11 && !eu.Contains('/'))) && id.Length > 0)
                    eu = (musicUrl ? "https://music.youtube.com/watch?v=" : "https://www.youtube.com/watch?v=") + id;
                if (string.IsNullOrEmpty(eu)) continue;
                var thumb = PickThumb(e);
                if (thumb.Length == 0 && ie == "youtube" && id.Length > 0) thumb = $"https://i.ytimg.com/vi/{id}/mqdefault.jpg";
                info.Entries.Add(new PlaylistEntry
                {
                    Url = eu,
                    Id = id.Length > 0 ? id : eu,
                    Title = Str(e, "title") is { Length: > 0 } t ? t : eu,
                    Uploader = Str(e, "uploader") is { Length: > 0 } u2 ? u2 : Str(e, "channel"),
                    Thumbnail = thumb,
                    Duration = Num(e, "duration"),
                    PublishedUnix = ParseEntryTime(e),
                });
            }
            if (info.Thumbnail.Length == 0) info.Thumbnail = info.Entries.FirstOrDefault()?.Thumbnail ?? "";
            return info;
        }

        // single video: gather heights, sizes and subtitles
        long bestAudio = 0;
        var sizes = new Dictionary<(int width, int height), long>();
        if (r.TryGetProperty("formats", out var fmts) && fmts.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fmts.EnumerateArray())
            {
                var vcodec = Str(f, "vcodec");
                var acodec = Str(f, "acodec");
                bool hasDrm = f.TryGetProperty("has_drm", out var drm) && drm.ValueKind is not (JsonValueKind.False or JsonValueKind.Null);
                if (hasDrm) continue;
                if (acodec.Length > 0 && acodec != "none" && acodec != "unknown")
                {
                    // The total bitrate includes video on combined streams. Only use it as a fallback for audio-only streams.
                    double kbps = Num(f, "abr");
                    if (kbps <= 0 && vcodec == "none") kbps = Num(f, "tbr");
                    if (double.IsFinite(kbps) && kbps > 0)
                    {
                        var low = acodec.ToLowerInvariant();
                        var codec = low == "opus" ? "Opus"
                            : (low == "aac" || low.StartsWith("mp4a.40.", StringComparison.Ordinal)) ? "AAC"
                            : low is "ec-3" or "ec+3" ? "Dolby Digital Plus"
                            : low == "ac-3" ? "AC-3"
                            : low == "vorbis" ? "Vorbis"
                            : low is "mp3" or "mp4a.6b" ? "MP3"
                            : low == "flac" ? "FLAC"
                            : acodec.ToUpperInvariant();
                        if (!info.AudioBitrateByCodec.TryGetValue(codec, out var cur) || kbps > cur)
                            info.AudioBitrateByCodec[codec] = kbps;
                    }
                }
                long size = (long)Math.Max(Num(f, "filesize"), Num(f, "filesize_approx"));
                int h = (int)Num(f, "height"), w = (int)Num(f, "width");
                if (h > 0 && vcodec != "none" && vcodec != "images")
                {
                    sizes[(w, h)] = Math.Max(size, sizes.GetValueOrDefault((w, h)));
                }
                else if (vcodec == "none" && acodec != "none" && size > bestAudio) bestAudio = size;
            }
        }
        info.AudioSize = bestAudio;
        info.OfferQualities(sizes, IsYouTubeUrl(info.Url));
        info.SubtitleLangs = Keys(r, "subtitles");
        info.AutoSubtitleLangs = Keys(r, "automatic_captions").Where(k => !k.Contains('-') || k.Length <= 5).Take(40).ToList();
        if (string.IsNullOrEmpty(info.Title)) info.Title = url;
        return info;
    }

    static async Task<LinkInfo> AnalyzeDirectAsync(string url, CancellationToken ct)
    {
        var info = new LinkInfo { Url = url, IsDirectFile = true };
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await Http.SendAsync(req, ct);
            info.DirectSize = resp.Content.Headers.ContentLength ?? 0;
            var cd = resp.Content.Headers.ContentDisposition?.FileNameStar ?? resp.Content.Headers.ContentDisposition?.FileName;
            if (!string.IsNullOrWhiteSpace(cd)) info.Title = cd.Trim('"');
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        if (string.IsNullOrEmpty(info.Title))
        {
            try { info.Title = Uri.UnescapeDataString(Path.GetFileName(new Uri(url).AbsolutePath)); } catch { }
            if (string.IsNullOrEmpty(info.Title)) info.Title = "download";
        }
        return info;
    }

    static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    static long? ParseEntryTime(JsonElement e)
    {
        var ts = (long)Math.Max(Num(e, "release_timestamp"), Num(e, "timestamp"));
        if (ts > 0) return ts;
        var d = Str(e, "release_date");
        if (d.Length != 8) d = Str(e, "upload_date");
        if (d.Length == 8 && DateTimeOffset.TryParseExact(d, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt))
            return dt.ToUnixTimeSeconds();
        return null;
    }

    static List<string> Keys(JsonElement e, string name)
    {
        var l = new List<string>();
        if (e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object)
            foreach (var p in v.EnumerateObject()) if (p.Name != "live_chat") l.Add(p.Name);
        return l;
    }

    static string PickThumb(JsonElement e)
    {
        var t = Str(e, "thumbnail");
        if (t.Length > 0) return t;
        if (e.TryGetProperty("thumbnails", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            string best = ""; double bw = 0;
            foreach (var th in arr.EnumerateArray())
            {
                var u = Str(th, "url"); var w = Num(th, "width");
                if (u.Length == 0) continue;
                if (best.Length == 0 || (w > bw && w <= 640)) { best = u; bw = w; }
            }
            return best;
        }
        return "";
    }

    // ---------- downloading ----------

    public static List<string> BuildDownloadArgs(DownloadItem it, bool signIn = false, string? folderOverride = null, bool premiumClients = false)
    {
        var o = it.Options;
        var s = Settings;
        var a = CommonArgs(signIn);
        if (premiumClients) AddPremiumClients(a);
        bool ff = HasFfmpeg;
        a.AddRange(new[] { "--newline", "--no-playlist", "--no-mtime", "--progress", "--no-simulate" });
        const string P = "@@P %(progress.downloaded_bytes)s %(progress.total_bytes)s %(progress.total_bytes_estimate)s %(progress.speed)s %(progress.eta)s %(progress.fragment_index)s %(progress.fragment_count)s %(info.vcodec)s %(info.format_id)s";
        // youtubedl-android only passes on lines shaped like yt-dlp's own "[download]  45.3% ... ETA 01:23",
        // so on Android the line starts that way and carries ClipHarbor's numbers after @@P.
        a.AddRange(new[] { "--progress-template", Runner != null ? $"download:[download] %(progress._percent_str)s {P} ETA 0:0" : "download:" + P });
        a.AddRange(new[] { "--print", "after_move:@@F %(filepath)s" });

        var folder = folderOverride ?? TargetFolder(it);
        a.Add("-P"); a.Add(folder);
        a.Add("-o");
        if (it.FileName.Length > 0) a.Add(SafeName(it.FileName).Replace("%", "%%") + ".%(ext)s"); // a name typed for this download
        else
        {
            a.Add(string.IsNullOrWhiteSpace(s.FileNameTemplate) ? "%(title)s.%(ext)s" : s.FileNameTemplate);
            // A long title in 日本語 or 中文 would go over the 255-byte limit for names outside Windows.
            if (!Platform.IsWindows) { a.Add("--trim-filenames"); a.Add(YtDlpNameChars(it).ToString(CultureInfo.InvariantCulture)); }
        }
        if (!string.IsNullOrWhiteSpace(s.SpeedLimit)) { a.Add("-r"); a.Add(s.SpeedLimit.Trim()); }
        // Several pieces at once on sites that send video in pieces (HLS/DASH: Twitch, X, Reddit, Vimeo, livestreams).
        // Not with a speed limit: yt-dlp applies the limit to each piece, so the total would go over it.
        else if (s.Connections > 1) { a.Add("-N"); a.Add(Math.Clamp(s.Connections, 1, 16).ToString(CultureInfo.InvariantCulture)); }
        if (!s.SkipExisting || it.ForceRedownload) a.Add("--force-overwrites");

        if (o.Kind == MediaKind.Animation)
        {
            // Only the picture is needed; prefer a single ready-made file so nothing has to be joined.
            // At most 1080p, counted on the smaller side as for videos, so a vertical one isn't cut to 608 px wide.
            const string tall = "[aspect_ratio<1][width<=1080]", wide = "[aspect_ratio>=?1][height<=1080]";
            a.AddRange(new[] { "-f", $"bv*{tall}[ext=mp4]/bv*{wide}[ext=mp4]/b{tall}[ext=mp4]/b{wide}[ext=mp4]/bv*{tall}/bv*{wide}/b{tall}/b{wide}/bv*/b" });
        }
        else if (o.Kind == MediaKind.Audio)
        {
            if (ff)
            {
                // Prefer original language, highest quality tier (e.g. YouTube Premium 256 kbps), and highest bitrate;
                // break ties in favor of the requested container/codec to avoid unnecessary lossy transcoding.
                var audioSort = o.Format switch
                {
                    "m4a" => "lang,quality,abr,aext:m4a",
                    "opus" => "lang,quality,abr,acodec:opus",
                    _ => "lang,quality,abr",
                };
                a.AddRange(new[] { "-f", "ba/b", "-S", audioSort, "-x", "--audio-format", o.Format, "--audio-quality", "0" });
            }
            else
            {
                a.AddRange(new[] { "-f", o.Format == "m4a" ? "ba[ext=m4a]/ba/b" : "ba/b", "-S", "lang,quality,abr" });
            }
        }
        else
        {
            int maxH = o.TargetSizeMB > 0 && ff ? ShrinkDownloadHeight(o.TargetSizeMB, it.DurationSeconds, o.MaxHeight) : o.MaxHeight;
            var filters = DownloadOptions.QualityFilters(maxH, IsYouTubeUrl(it.Url));
            string Each(string before, string after = "") => string.Concat(filters.Select(f => before + f + after + "/"));
            if (ff)
            {
                var sort = maxH > 0 ? $"res:{maxH}" : "res";
                if (o.Format == "mp4") sort += ",vcodec:h264,ext:mp4:m4a";
                else if (o.Format == "webm") sort += ",vcodec:vp9,acodec:opus,ext:webm:webm";
                // Joining copies the streams as they are, and WebM can't hold H.264/AAC: those are joined into MKV
                // first, then converted below.
                var spec = maxH > 0 ? Each("bv*", "+ba") + Each("b") + "bv*+ba/b" : "bv*+ba/b";
                a.AddRange(new[] { "-f", spec, "-S", sort, "--merge-output-format", o.Format == "webm" ? "webm/mkv" : o.Format });
                // --merge-output-format only applies when two streams are joined; a site's single ready-made
                // file keeps its own type. MP4 and MKV can take it as it is (MKV holds anything); WebM only
                // holds VP8/VP9/AV1 with Opus/Vorbis, so a file in another type is converted (yt-dlp leaves
                // one that's already WebM alone).
                if (o.Format is "mp4" or "mkv") { a.Add("--remux-video"); a.Add(o.Format); }
                else if (o.Format == "webm") { a.Add("--recode-video"); a.Add("webm"); }
            }
            else
            {
                a.AddRange(new[] { "-f", o.Format is "mp4" or "webm" && maxH > 0 ? Each("b", $"[ext={o.Format}]") + Each("b") + "b"
                    : o.Format is "mp4" or "webm" ? $"b[ext={o.Format}]/b" : maxH > 0 ? Each("b") + "b" : "b" });
            }
        }

        if (o.Subtitles && o.Kind == MediaKind.Video)
        {
            a.Add("--write-subs");
            if (!o.SkipAutoSubtitles) a.Add("--write-auto-subs");
            a.Add("--sub-langs"); a.Add(SubtitleLangsArg(o));
            if (ff)
            {
                // WebM can only hold WebVTT subtitles; SRT would stay beside the video instead.
                a.AddRange(new[] { "--convert-subs", o.EmbedSubtitles && o.Format == "webm" ? "vtt" : "srt" });
                // yt-dlp keeps the .srt files next to the video when --write-subs is given with
                // --embed-subs; no-keep-subs deletes them once they're inside the video.
                if (o.EmbedSubtitles) a.AddRange(new[] { "--embed-subs", "--compat-options", "no-keep-subs" });
            }
        }
        if (it.IsClip && ff)
        {
            // Only that stretch is downloaded; cutting exactly at the times re-encodes a moment around each cut.
            a.AddRange(new[] { "--download-sections", $"*{Secs(it.ClipStart)}-{Secs(it.ClipEnd)}", "--force-keyframes-at-cuts" });
        }
        // SponsorBlock (YouTube only; yt-dlp ignores it elsewhere). Its times are for the whole video, so not for clips.
        if (ff && !it.IsClip && o.Kind != MediaKind.Animation && s.SponsorBlock is "mark" or "remove")
            a.AddRange(new[] { s.SponsorBlock == "remove" ? "--sponsorblock-remove" : "--sponsorblock-mark", SponsorCategories });
        if (ff && s.EmbedMetadata && o.Kind != MediaKind.Animation) a.Add("--embed-metadata");
        if (ff && s.EmbedThumbnail && (o.Kind == MediaKind.Video ? o.Format is "mp4" or "mkv" : o.Format is "mp3" or "m4a" or "flac" or "opus")) a.Add("--embed-thumbnail");
        a.Add("--");
        a.Add(it.Url);
        return a;
    }

    /// <summary>Paid promotions, self-promotion and "like and subscribe" reminders.</summary>
    const string SponsorCategories = "sponsor,selfpromo,interaction";

    static string Secs(double s) => s.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>A time for a file name, without colons (not allowed on Windows): 1m05s, 1h02m03s, and 1m05.25s
    /// when it isn't a whole second (as precise as what yt-dlp is given, so different parts get different names).</summary>
    public static string TimeForName(double s)
    {
        s = Math.Round(Math.Max(0, s), 3);
        var whole = Math.Floor(s);
        var frac = Math.Round(s - whole, 3);
        var t = TimeSpan.FromSeconds(whole);
        var secs = t.Seconds.ToString("00", CultureInfo.InvariantCulture) + (frac > 0 ? frac.ToString(".###", CultureInfo.InvariantCulture) : "");
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}m{secs}s" : $"{t.Minutes}m{secs}s";
    }

    /// <summary>The file name for part of a video: "Title (1m05s-2m10s)". A long title is shortened so the
    /// times always fit (otherwise two parts of one video could end up with the same name).</summary>
    public static string ClipFileName(string title, double start, double end)
    {
        var suffix = $" ({TimeForName(start)}-{TimeForName(end)})";
        var name = SafeName(title.Length > 0 ? title : "clip");
        var head = Fit(name, NameLimit - suffix.Length, NameBytes - suffix.Length).TrimEnd(' ', '.');
        return (head.Length > 0 ? head : "clip") + suffix;
    }

    /// <summary>Reads a time typed as 90, 1:30, 1:02:03 or 1:30.5. Returns -1 when it can't be read.</summary>
    public static double ParseTime(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return -1;
        double total = 0;
        foreach (var part in t.Split(':'))
        {
            if (!double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || !double.IsFinite(v) || v < 0) return -1;
            total = total * 60 + v;
            if (!double.IsFinite(total)) return -1;
        }
        return total;
    }

    // The Windows list on every system, so folders stay valid when copied between computers.
    static readonly char[] BadNameChars = "<>:\"/\\|?*".Concat(Enumerable.Range(0, 32).Select(i => (char)i)).ToArray();

    public static string SafeName(string s)
    {
        var bad = BadNameChars;
        var r = new string(s.Select(c => bad.Contains(c) ? '_' : c).ToArray()).Trim().TrimEnd(' ', '.');
        var fit = Fit(r, NameLimit, NameBytes);
        if (fit.Length < r.Length) r = fit.TrimEnd(' ', '.');
        return r.Length == 0 ? "download" : r;
    }

    /// <summary>Longest name ClipHarbor makes, before the file type.</summary>
    const int NameLimit = 120;
    /// <summary>Linux, Android and macOS allow 255 bytes per name, and characters like 日本 take 3 bytes each;
    /// this leaves room for the file type and yt-dlp's temporary endings (".f137.webm.part"). Windows counts
    /// characters instead.</summary>
    static int NameBytes => Platform.IsWindows ? int.MaxValue : 180;
    /// <summary>The name of a converted copy, before its additions (" (20 MB)", " (2)", ".shrinking.mp4", ".part"):
    /// the source's name, shortened if needed so they still fit (a file from elsewhere can use all 255 bytes).</summary>
    static string ShortForCopy(string name)
    {
        var fit = Fit(name, int.MaxValue, NameBytes);
        return fit.Length < name.Length && fit.TrimEnd(' ', '.') is { Length: > 0 } f ? f : name;
    }

    /// <summary>The --trim-filenames length for a name yt-dlp makes itself (from the name template). yt-dlp counts
    /// characters, but the limit outside Windows is in bytes: a letter takes 1, 日本 3 each, an emoji 4. So it's as
    /// many characters as fit in <see cref="NameBytes"/> if every one were as wide as the widest in the parts of the
    /// name known here (title, channel, playlist), and 4 bytes each when none is known. It's a limit, not the
    /// title's own length: the template may add more, and the title may come out longer than first listed.</summary>
    static int YtDlpNameChars(DownloadItem it)
    {
        var known = new[] { it.Title, it.Uploader, it.Playlist }.Where(s => s.Length > 0).ToList();
        int widest = known.Count == 0 ? 4 : known.SelectMany(s => s.EnumerateRunes()).Select(r => r.Utf8SequenceLength).DefaultIfEmpty(4).Max();
        return NameBytes / widest;
    }

    /// <summary>The longest start of <paramref name="s"/> within both limits, never splitting an emoji (or other
    /// two-part character) in half: half of one can't be passed on to yt-dlp.</summary>
    static string Fit(string s, int maxChars, int maxBytes)
    {
        int i = 0, bytes = 0;
        while (i < s.Length)
        {
            int len = char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]) ? 2 : 1;
            int b = Encoding.UTF8.GetByteCount(s.AsSpan(i, len));
            if (i + len > maxChars || bytes + b > maxBytes) break;
            i += len; bytes += b;
        }
        return s[..i];
    }

    /// <summary>The destination folder for an item (default folder when unset, plus playlist subfolder when enabled).</summary>
    static string TargetFolder(DownloadItem it)
    {
        var folder = string.IsNullOrWhiteSpace(it.Options.Folder) ? AppState.DefaultFolder() : it.Options.Folder;
        if (it.Options.PlaylistSubfolder && !string.IsNullOrWhiteSpace(it.Playlist)) folder = Path.Combine(folder, SafeName(it.Playlist));
        return folder;
    }

    static string RedownloadStageDir(DownloadItem it, string destFolder) =>
        Path.Combine(destFolder, ".ch-dl-" + it.Id[..Math.Min(8, it.Id.Length)]);

    static bool IsInsideAnyStage(string path)
    {
        for (var d = Path.GetDirectoryName(path); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
            if (Path.GetFileName(d).StartsWith(".ch-dl-", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static bool SamePath(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        try { a = Path.GetFullPath(a); b = Path.GetFullPath(b); } catch { }
        return string.Equals(a, b, Platform.IsLinux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>True when <paramref name="fullPath"/> lies strictly inside <paramref name="rootDir"/>,
    /// without rejecting valid filenames that start with ".." (such as "..trailer.mp4").</summary>
    static bool TryRelativePathInside(string rootDir, string fullPath, out string relativePath)
    {
        var rootFull = Path.GetFullPath(rootDir);
        var targetFull = Path.GetFullPath(fullPath);
        relativePath = Path.GetRelativePath(rootFull, targetFull);
        if (string.IsNullOrEmpty(relativePath) || relativePath == "." || Path.IsPathRooted(relativePath))
            return false;
        if (relativePath == ".."
            || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            return false;
        return true;
    }

    /// <summary>Deletes any leftover staging folder from an unfinished "Download again" run.</summary>
    public static void CleanupRedownloadStage(DownloadItem it)
    {
        var dirs = new HashSet<string>(Platform.IsLinux ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase)
        {
            TargetFolder(it),
        };
        if (!string.IsNullOrEmpty(it.RedownloadTarget) && Path.GetDirectoryName(it.RedownloadTarget) is { Length: > 0 } origDir)
            dirs.Add(origDir);
        foreach (var d in dirs)
        {
            try
            {
                var stage = RedownloadStageDir(it, d);
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
            }
            catch { }
        }
    }

    /// <summary>Runs one download; reports progress through the item fields. Returns when finished.</summary>
    public static async Task RunDownloadAsync(DownloadItem it, CancellationToken ct, Func<string, Task<bool>>? ownedByOther = null)
    {
        bool animation = it.Options.Kind == MediaKind.Animation;
        if (animation && !HasFfmpeg)
            throw new InvalidOperationException("Making GIF or WebP files needs the converter (ffmpeg). Open Settings → Download engine to add it.");

        bool shrink = it.Options.Kind == MediaKind.Video && it.Options.TargetSizeMB > 0;
        if (shrink && !HasFfmpeg)
            throw new InvalidOperationException("Making a video smaller needs the converter (ffmpeg). Open Settings → Download engine to add it.");
        if (it.IsClip && !HasFfmpeg)
            throw new InvalidOperationException("Downloading part of a video needs the converter (ffmpeg). Open Settings → Download engine to add it.");

        // Converting a file that's already on this computer.
        if (it.SourceFile.Length > 0)
        {
            if (!File.Exists(it.SourceFile)) throw new InvalidOperationException("The video file isn't there anymore: " + it.SourceFile);
            if (animation) await MakeAnimationAsync(it, it.SourceFile, keepSource: true, ct);
            else if (shrink) await ShrinkAsync(it, it.SourceFile, keepSource: true, ct, fromMenu: true);
            it.ForceRedownload = false;
            it.RedownloadTarget = "";
            return;
        }

        // Explicit re-download ("Download again" / format change): stage into a sibling folder in the destination
        // directory so any existing file stays intact until transfer and conversion succeed, then commit safely.
        string? stage = null;
        string previousFilePath = it.FilePath;
        string destFolder = TargetFolder(it);
        string stageSig = StageOptionsSignature(it);
        bool resumePendingCommit = false;
        if (it.ForceRedownload)
        {
            if (string.IsNullOrEmpty(it.RedownloadTarget) && !string.IsNullOrEmpty(it.FilePath) && !IsInsideAnyStage(it.FilePath))
                it.RedownloadTarget = it.FilePath;
            if (string.IsNullOrWhiteSpace(it.Options.Folder) && !string.IsNullOrEmpty(it.RedownloadTarget)
                && Path.GetDirectoryName(it.RedownloadTarget) is { Length: > 0 } origDir)
                destFolder = origDir;
            Directory.CreateDirectory(destFolder);
            stage = RedownloadStageDir(it, destFolder);
            // Only resume a sidecar-only commit when options are unchanged and every recorded pending file still
            // exists in stage (checked before creating an empty stage folder, so a vanished stage re-downloads).
            bool sameOptions = string.IsNullOrEmpty(it.PendingStageSignature)
                || string.Equals(it.PendingStageSignature, stageSig, StringComparison.Ordinal);
            resumePendingCommit = sameOptions
                && !string.IsNullOrEmpty(it.PendingStageStem)
                && it.PendingStageFiles.Count > 0
                && !string.IsNullOrEmpty(it.RedownloadTarget)
                && File.Exists(it.RedownloadTarget)
                && Directory.Exists(stage)
                && it.PendingStageFiles.All(rel => TryResolveInside(stage, rel, out var full) && File.Exists(full));
            if (!resumePendingCommit && Directory.Exists(stage))
            {
                if (!sameOptions)
                {
                    // Options changed (e.g. different format or subtitle languages): start with a completely clean stage.
                    try { Directory.Delete(stage, true); } catch { }
                }
                else
                {
                    // Remove any completed leftover files from an earlier attempt (e.g. old subtitles) while keeping .part files.
                    foreach (var old in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
                        if (!old.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                            try { File.Delete(old); } catch { }
                }
            }
            Directory.CreateDirectory(stage);
        }

        async Task FetchSourceAsync()
        {
            if (it.Direct || (!HasEngine && LooksDirect(it.Url)))
                await DirectDownloadAsync(it, ct, stage);
            else
                await YtDlpDownloadAsync(it, ct, stage);
        }

        bool committed = false, retainStage = false;
        try
        {
            if (resumePendingCommit)
            {
                retainStage = true;
                it.SavedSidecarSubtitles = false;
                await CommitPendingStageFilesAsync(it, stage!, it.RedownloadTarget, it.PendingStageStem, it.PendingStageOverwrite, ownedByOther);
                committed = true;
                it.FilePath = it.RedownloadTarget;
                it.TotalBytes = new FileInfo(it.RedownloadTarget).Length;
                if (!it.SavedSidecarSubtitles && it.SubtitleFiles.Any(p => IsMatchingSidecarFor(p, it.FilePath)))
                    it.SavedSidecarSubtitles = true;
                it.HasSubtitles = await DetectSavedSubtitlesAsync(it, ct);
                await AddFrameThumbnailAsync(it, ct);
                it.Progress = 1; it.Phase = "";
                it.ForceRedownload = false;
                it.RedownloadTarget = "";
                it.PendingStageStem = "";
                it.PendingStageOverwrite = false;
                it.PendingStageSignature = "";
                it.PendingStageFiles.Clear();
                return;
            }
            it.HasSubtitles = null;
            it.SavedSidecarSubtitles = false;
            it.EmbeddedSubtitlesReported = false;
            it.PendingStageStem = "";
            it.PendingStageOverwrite = false;
            it.PendingStageSignature = stageSig;
            it.PendingStageFiles.Clear();

            await FetchSourceAsync();

            string? keptVideoInStage = null;
            if (animation || shrink)
            {
                if (string.IsNullOrEmpty(it.FilePath) || !File.Exists(it.FilePath))
                    throw new InvalidOperationException("The video downloaded, but its file couldn't be found to convert.");
                // If SkipExisting reused an existing file that belongs to a DIFFERENT URL, download our own copy
                // under a free name before converting — otherwise the GIF/compressed video would come from the wrong video.
                if (it.AlreadyThere.Length > 0 && ownedByOther != null && await ownedByOther(it.FilePath))
                {
                    var dir = Path.GetDirectoryName(it.FilePath) ?? "";
                    var name = it.FileName.Length > 0 ? it.FileName : Path.GetFileNameWithoutExtension(it.FilePath);
                    it.FileName = FreeName(dir, name);
                    it.FilePath = ""; it.AlreadyThere = ""; it.ResumeValidator = "";
                    it.Progress = 0; it.DoneBytes = 0; it.TotalBytes = 0; it.Phase = "";
                    await FetchSourceAsync();
                    if (string.IsNullOrEmpty(it.FilePath) || !File.Exists(it.FilePath))
                        throw new InvalidOperationException("The video downloaded, but its file couldn't be found to convert.");
                }
                // A video that was already there (skipped as "already downloaded") isn't this download's to delete:
                // it may be one downloaded earlier on its own, or another row's file.
                bool reused = it.AlreadyThere.Length > 0;
                if (animation && it.Options.KeepVideo && stage != null) keptVideoInStage = it.FilePath;
                if (animation) await MakeAnimationAsync(it, it.FilePath, it.Options.KeepVideo || reused, ct);
                else await ShrinkAsync(it, it.FilePath, keepSource: reused, ct);
            }

            if (stage != null)
            {
                retainStage = true;
                await CommitStagedRedownloadAsync(it, stage, destFolder, keptVideoInStage, stageSig, ownedByOther);
                committed = true;
            }
            it.HasSubtitles = await DetectSavedSubtitlesAsync(it, ct);
            await AddFrameThumbnailAsync(it, ct);
            it.ForceRedownload = false;
            it.RedownloadTarget = "";
            it.PendingStageStem = "";
            it.PendingStageOverwrite = false;
            it.PendingStageSignature = "";
            it.PendingStageFiles.Clear();
        }
        catch
        {
            // Never leave FilePath pointing into the temporary staging folder after a failed download or commit.
            if (stage != null && !string.IsNullOrEmpty(it.FilePath) && TryRelativePathInside(stage, it.FilePath, out _))
                it.FilePath = IsInsideAnyStage(previousFilePath) ? "" : previousFilePath;
            throw;
        }
        finally
        {
            if (stage != null && Directory.Exists(stage))
            {
                // Clean up after a successful commit; on failure/cancel, keep stage if commit failed with
                // staged files still waiting for retry, or if resumable .part files exist.
                try
                {
                    bool keepForRetry = (retainStage && Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories).Any())
                        || Directory.EnumerateFiles(stage, "*.part", SearchOption.AllDirectories).Any();
                    if (committed || !keepForRetry)
                        Directory.Delete(stage, true);
                }
                catch { }
            }
        }
    }

    static bool TryResolveInside(string rootDir, string relPath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrEmpty(relPath) || Path.IsPathRooted(relPath)) return false;
        var combined = Path.Combine(rootDir, relPath);
        if (!TryRelativePathInside(rootDir, combined, out _)) return false;
        fullPath = Path.GetFullPath(combined);
        return true;
    }

    /// <summary>The languages for yt-dlp's --sub-langs. Without automatic subtitles there's often no plain "en" track,
    /// only the "en-GB" its maker picked, so a typed "en" then takes the regional ones too.</summary>
    static string SubtitleLangsArg(DownloadOptions o)
    {
        if (o.SubtitleLanguages.Count == 0) return "en.*";
        if (!o.SkipAutoSubtitles || o.ExactSubtitleLanguages) return string.Join(",", o.SubtitleLanguages);
        return string.Join(",", o.SubtitleLanguages.Select(l =>
            Regex.IsMatch(l, "^[A-Za-z]{2,3}$") && !l.Equals("all", StringComparison.OrdinalIgnoreCase) ? l + "(-.*)?" : l));
    }

    static string StageOptionsSignature(DownloadItem it)
    {
        var o = it.Options;
        var langs = string.Join(",", o.SubtitleLanguages.Select(l => l.Trim().ToLowerInvariant()));
        return $"{o.Kind}|{o.Format}|{o.MaxHeight}|{o.TargetSizeMB}|{o.Subtitles}|{o.EmbedSubtitles}|{langs}|{o.Folder}|{o.PlaylistSubfolder}|{o.AnimationWidth}|{o.KeepVideo}|{it.FileName}|{it.ClipStart}|{it.ClipEnd}"
            + (o.SkipAutoSubtitles ? "|noauto" : ""); // only when on, so downloads paused in an older version still match
    }

    static bool IsSubtitleExt(string ext) => ext is ".srt" or ".vtt" or ".ass" or ".lrc";

    static async Task CommitStagedRedownloadAsync(DownloadItem it, string stage, string destFolder, string? keptVideoInStage, string stageSig, Func<string, Task<bool>>? ownedByOther)
    {
        if (string.IsNullOrEmpty(it.FilePath) || !File.Exists(it.FilePath))
            throw new InvalidOperationException("The download finished, but its file couldn't be found to save.");
        if (!TryRelativePathInside(stage, it.FilePath, out var rel))
            throw new InvalidOperationException("Couldn't save the downloaded file to its destination folder.");

        var mainFull = Path.GetFullPath(it.FilePath);
        var origStem = Path.GetFileNameWithoutExtension(mainFull);
        var videoExt = Path.GetExtension(mainFull);
        var srcDir = Path.GetDirectoryName(mainFull)!;
        var defaultDest = Path.Combine(destFolder, rel);
        var dstDir = Path.GetDirectoryName(defaultDest)!;

        // Collect sidecar subtitles before choosing the final basename so a subtitle-only collision
        // (e.g. existing movie.en.srt with no movie.mp4) picks a free basename for video + subtitles together.
        var subs = new List<(string relPath, string suffix)>();
        if (it.Options.Subtitles)
        {
            foreach (var sub in Directory.EnumerateFiles(srcDir))
            {
                if (SamePath(sub, mainFull)) continue;
                var ext = Path.GetExtension(sub).ToLowerInvariant();
                if (!IsSubtitleExt(ext)) continue;
                if (!TryRelativePathInside(stage, sub, out var subRel)) continue;
                var (_, suffix) = SplitSubtitleName(Path.GetFileName(sub), origStem, origStem);
                subs.Add((subRel, suffix));
            }
        }

        // For an explicit re-download in the same folder and format (including previously numbered files such as
        // "movie (2).mp4"), target the row's recorded RedownloadTarget first and check that it's still safe to replace.
        bool replaceRecorded = !string.IsNullOrEmpty(it.RedownloadTarget)
            && Path.GetDirectoryName(it.RedownloadTarget) is { Length: > 0 } recDir
            && SamePath(recDir, dstDir)
            && string.Equals(Path.GetExtension(it.RedownloadTarget), videoExt, StringComparison.OrdinalIgnoreCase);
        var primaryDest = replaceRecorded ? it.RedownloadTarget : defaultDest;
        bool canOverwriteMain = !Settings.SkipExisting || replaceRecorded;
        var dest = await MoveGroupMainAsync(mainFull, dstDir, primaryDest, origStem, videoExt, subs.Select(s => s.suffix).ToList(), canOverwriteMain, ownedByOther);

        bool renamed = !SamePath(dest, primaryDest);
        bool canOverwriteSub = !Settings.SkipExisting || (canOverwriteMain && !renamed);
        it.FilePath = dest;
        it.TotalBytes = new FileInfo(dest).Length;
        it.RedownloadTarget = dest;
        it.PendingStageStem = origStem;
        it.PendingStageOverwrite = canOverwriteSub;
        it.PendingStageSignature = stageSig;
        it.PendingStageFiles.Clear();
        if (keptVideoInStage != null && File.Exists(keptVideoInStage) && TryRelativePathInside(stage, keptVideoInStage, out var kRel))
            it.PendingStageFiles.Add(kRel);
        foreach (var s in subs) it.PendingStageFiles.Add(s.relPath);

        if (it.PendingStageFiles.Count > 0)
            await CommitPendingStageFilesAsync(it, stage, dest, origStem, canOverwriteSub, ownedByOther);
    }

    /// <summary>Moves every recorded pending sidecar file from <paramref name="stage"/> into the video's destination
    /// folder, removing each entry only after its move succeeds so a missing or obstructed file never silently passes.
    /// With SkipExisting enabled, existing subtitles are only overwritten when this row created them.</summary>
    static async Task CommitPendingStageFilesAsync(DownloadItem it, string stage, string committedDest, string origStem, bool canOverwriteSub, Func<string, Task<bool>>? ownedByOther)
    {
        var dstDir = Path.GetDirectoryName(committedDest)!;
        var finalStem = Path.GetFileNameWithoutExtension(committedDest);
        foreach (var rel in it.PendingStageFiles.ToList())
        {
            if (!TryResolveInside(stage, rel, out var fullSrc) || !File.Exists(fullSrc))
                throw new FileNotFoundException("A staged sidecar file is missing and couldn't be saved.", rel);
            var ext = Path.GetExtension(fullSrc).ToLowerInvariant();
            if (IsSubtitleExt(ext))
            {
                var (subStem, subSuffix) = SplitSubtitleName(Path.GetFileName(fullSrc), origStem, finalStem);
                var expectedDest = Path.Combine(dstDir, subStem + subSuffix);
                bool ownedByThisRow = it.SubtitleFiles.Any(p => SamePath(p, expectedDest));
                bool allowOverwriteThisSub = !Settings.SkipExisting || (canOverwriteSub && ownedByThisRow);
                var movedSub = await MoveWithSuffixAsync(fullSrc, dstDir, subStem, subSuffix, allowOverwriteThisSub, ownedByOther);
                it.SavedSidecarSubtitles = true;
                if (!it.SubtitleFiles.Any(p => SamePath(p, movedSub))) it.SubtitleFiles.Add(movedSub);
            }
            else
            {
                var kCandidate = Path.Combine(dstDir, Path.GetFileName(fullSrc));
                bool canOverwriteKept = !Settings.SkipExisting || SamePath(kCandidate, committedDest);
                await MoveIntoDestinationAsync(fullSrc, kCandidate, canOverwriteKept, ownedByOther);
            }
            it.PendingStageFiles.Remove(rel);
        }
        if (it.PendingStageFiles.Count > 0)
            throw new InvalidOperationException("Not all staged files could be saved.");
    }

    /// <summary>Moves the staged main video into <paramref name="dir"/>. When overwriting is allowed and safe,
    /// replaces <paramref name="primaryDest"/>; otherwise picks the first free basename (<c>baseStem</c>,
    /// <c>baseStem (2)</c>, …) where both the video AND all of its matching sidecar subtitle paths are free.</summary>
    static async Task<string> MoveGroupMainAsync(string src, string dir, string primaryDest, string baseStem, string ext, List<string> subSuffixes, bool allowOverwrite, Func<string, Task<bool>>? ownedByOther)
    {
        Directory.CreateDirectory(dir);
        if (allowOverwrite && (ownedByOther == null || !await ownedByOther(primaryDest)))
        {
            File.Move(src, primaryDest, true);
            return primaryDest;
        }
        var candidateStem = baseStem;
        for (int n = 2; ; n++)
        {
            var videoPath = Path.Combine(dir, candidateStem + ext);
            bool taken = File.Exists(videoPath) || (ownedByOther != null && await ownedByOther(videoPath));
            if (!taken)
            {
                foreach (var suf in subSuffixes)
                {
                    var subPath = Path.Combine(dir, candidateStem + suf);
                    if (File.Exists(subPath) || (ownedByOther != null && await ownedByOther(subPath)))
                    {
                        taken = true;
                        break;
                    }
                }
            }
            if (!taken)
            {
                try { File.Move(src, videoPath); return videoPath; }
                catch (IOException) when (File.Exists(videoPath) && n < 10000) { }
            }
            if (n >= 10000) throw new IOException("Couldn't find a free filename for " + baseStem + ext);
            candidateStem = $"{baseStem} ({n})";
        }
    }

    /// <summary>Rebases a sidecar subtitle filename (e.g. "trailer.en.srt") onto the video's final stem
    /// (e.g. "trailer (2)") while preserving its language + extension suffix (".en.srt").</summary>
    static (string stem, string suffix) SplitSubtitleName(string subFileName, string origVideoStem, string finalVideoStem)
    {
        var cmp = Platform.IsLinux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (subFileName.Length > origVideoStem.Length
            && subFileName.StartsWith(origVideoStem, cmp)
            && subFileName[origVideoStem.Length] == '.')
            return (finalVideoStem, subFileName[origVideoStem.Length..]);
        return (Path.GetFileNameWithoutExtension(subFileName), Path.GetExtension(subFileName));
    }

    /// <summary>Moves a staged file into its destination folder, replacing in place only when allowed and not owned
    /// by another download; otherwise picks the next free "Name (2).ext" without overwriting existing files.</summary>
    static Task<string> MoveIntoDestinationAsync(string src, string dest, bool allowOverwrite, Func<string, Task<bool>>? ownedByOther) =>
        MoveWithSuffixAsync(src, Path.GetDirectoryName(dest)!, Path.GetFileNameWithoutExtension(dest), Path.GetExtension(dest), allowOverwrite, ownedByOther);

    static async Task<string> MoveWithSuffixAsync(string src, string dir, string stem, string suffix, bool allowOverwrite, Func<string, Task<bool>>? ownedByOther)
    {
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, stem + suffix);
        if (allowOverwrite && (ownedByOther == null || !await ownedByOther(dest)))
        {
            File.Move(src, dest, true);
            return dest;
        }
        var candidate = dest;
        for (int n = 2; ; n++)
        {
            bool taken = File.Exists(candidate) || (ownedByOther != null && await ownedByOther(candidate));
            if (!taken)
            {
                try { File.Move(src, candidate); return candidate; }
                catch (IOException) when (File.Exists(candidate) && n < 10000) { }
            }
            if (n >= 10000) throw new IOException("Couldn't find a free filename for " + stem + suffix);
            candidate = Path.Combine(dir, $"{stem} ({n}){suffix}");
        }
    }

    // ---------- fit to a size ----------

    /// <summary>Maximum output height that stays sharp for a given H.264 video bitrate.</summary>
    static int ShrinkHeightForBitrate(int videoKbps) =>
        videoKbps >= 12000 ? 2160
        : videoKbps >= 7000 ? 1440
        : videoKbps >= 3500 ? 1080
        : videoKbps >= 1200 ? 720
        : videoKbps >= 600 ? 480
        : videoKbps >= 300 ? 360
        : 240;

    /// <summary>Predicts what <see cref="ShrinkAsync"/> will do for a given length and size limit:
    /// 0 means too long to fit (&lt; 60 kbps video), otherwise the max output height (240..2160).</summary>
    public static int ShrinkOutputHeight(int targetSizeMb, double durationSeconds)
    {
        if (targetSizeMb <= 0 || durationSeconds <= 0) return 2160;
        double totalKbps = (long)targetSizeMb * 1_000_000 * 8 * 0.96 / 1000 / durationSeconds;
        int audioKbps = totalKbps > 1000 ? 128 : totalKbps > 400 ? 96 : totalKbps > 160 ? 64 : 32;
        int videoKbps = (int)(totalKbps - audioKbps);
        return videoKbps < 60 ? 0 : ShrinkHeightForBitrate(videoKbps);
    }

    /// <summary>Reads a finished video's picture size from its file, for the quality shown in the list. Never fails
    /// or holds up the download: without a size the list shows the quality that was asked for.</summary>
    public static async Task RecordVideoSizeAsync(DownloadItem it)
    {
        it.VideoWidth = it.VideoHeight = 0;
        if (Runner != null || it.Direct || it.Options.Kind != MediaKind.Video
            || string.IsNullOrEmpty(it.FilePath) || !File.Exists(it.FilePath) || Ffmpeg is not { } ff) return;
        try
        {
            using var quick = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            // (ffmpeg describes the file, then stops with an error because it was given nothing to make.)
            var (_, _, text) = await RunProcessOnceAsync(ff, new[] { "-hide_banner", "-nostdin", "-i", it.FilePath }, quick.Token);
            if (ParseVideoSize(text) is { } size) (it.VideoWidth, it.VideoHeight) = size;
        }
        catch { }
    }

    /// <summary>The picture size in ffmpeg's description of a file, leaving out an embedded cover picture.</summary>
    static (int width, int height)? ParseVideoSize(string text)
    {
        foreach (var line in text.Split('\n'))
            if (!line.Contains("(attached pic)") && Regex.Match(line, @"Stream #.*Video:.*?, (\d{2,5})x(\d{2,5})") is { Success: true } m)
                return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        return null;
    }

    /// <summary>Pictures taken from downloaded videos that came without a thumbnail (AddFrameThumbnailAsync).
    /// Ones whose download is gone from the list are removed when ClipHarbor starts (AppState.Load).</summary>
    public static string ThumbsDir => Path.Combine(Platform.DataDir, "thumbs");

    /// <summary>A video that came without a thumbnail (a Reddit comment video, a direct file link) gets a frame
    /// from itself, about a second in, so its row isn't a blank tile. Never fails the download.</summary>
    static async Task AddFrameThumbnailAsync(DownloadItem it, CancellationToken ct)
    {
        if (Runner != null || it.ThumbnailUrl.Length > 0 || it.Options.Kind == MediaKind.Audio
            || string.IsNullOrEmpty(it.FilePath) || !File.Exists(it.FilePath) || Ffmpeg is not { } ff) return;
        try
        {
            Directory.CreateDirectory(ThumbsDir);
            var target = Path.Combine(ThumbsDir, it.Id + ".jpg");
            using var quick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            quick.CancelAfter(TimeSpan.FromSeconds(20));
            var at = it.DurationSeconds > 2 ? "1" : "0";
            var (code, _, _) = await RunProcessOnceAsync(ff, new[] { "-hide_banner", "-nostdin", "-y", "-ss", at, "-i", it.FilePath,
                "-frames:v", "1", "-vf", "scale=320:-2", "-q:v", "4", target }, quick.Token);
            if (code == 0 && File.Exists(target) && new FileInfo(target).Length > 0) it.ThumbnailUrl = target;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
    }

    /// <summary>ffmpeg's scale filter for a shrunk copy: the smaller side at most <paramref name="maxSide"/> (the height
    /// of a wide video, the width of a vertical one), the other side following, both even, never made bigger.</summary>
    static string ShrinkScale(int maxSide) =>
        $"scale='if(gte(iw,ih),-2,trunc(min({maxSide},iw)/2)*2)':'if(gte(iw,ih),trunc(min({maxSide},ih)/2)*2,-2)'";

    /// <summary>Caps the downloaded video height when a size limit leaves too little room for 4K/1080p, so
    /// ClipHarbor doesn't pull a huge 4K stream only to crush it down to 480p/360p — while staying uncapped
    /// whenever the budget (&gt;= 4 Mbps) can plausibly keep native or re-encoded 4K/1440p.</summary>
    public static int ShrinkDownloadHeight(int targetSizeMb, double durationSeconds, int chosenMaxHeight)
    {
        if (targetSizeMb <= 0) return chosenMaxHeight;
        int cap;
        if (durationSeconds <= 0)
            cap = targetSizeMb < 100 ? 1080 : 0;
        else
        {
            double totalKbps = (long)targetSizeMb * 1_000_000 * 8 * 0.96 / 1000 / durationSeconds;
            cap = totalKbps >= 4_000 ? 0 : totalKbps >= 1_200 ? 1080 : totalKbps >= 600 ? 720 : 480;
        }
        if (cap == 0) return chosenMaxHeight;
        return chosenMaxHeight > 0 ? Math.Min(chosenMaxHeight, cap) : cap;
    }

    /// <summary>Short note shown under the Size limit dropdown explaining what will happen to the download.</summary>
    public static (string text, bool warn) SizeLimitNote(int targetSizeMb, LinkInfo? info, int pickedHeight, double effectiveDuration)
    {
        if (targetSizeMb <= 0) return ("", false);
        double dur = effectiveDuration > 0 ? effectiveDuration : (info is { IsPlaylist: false, Duration: > 0 } ? info.Duration : 0);
        if (dur <= 0)
            return targetSizeMb < 100
                ? ($"Downloads at up to 1080p and fits files over {DownloadOptions.SizeText(targetSizeMb)} into MP4.", false)
                : ($"Files over {DownloadOptions.SizeText(targetSizeMb)} are re-encoded to MP4; smaller files stay as downloaded.", false);

        int maxH = ShrinkOutputHeight(targetSizeMb, dur);
        if (maxH == 0)
            return ($"Too long to fit in {DownloadOptions.SizeText(targetSizeMb)} — pick a bigger size or only part of it.", true);

        long estBytes = 0;
        int actualHeight = pickedHeight;
        if (info is { IsPlaylist: false } && info.SizeByHeight.Count > 0)
        {
            var match = pickedHeight > 0
                ? info.SizeByHeight.Where(kv => kv.Key <= pickedHeight).OrderByDescending(kv => kv.Key).FirstOrDefault()
                : info.SizeByHeight.OrderByDescending(kv => kv.Key).FirstOrDefault();
            if (match.Value > 0)
            {
                actualHeight = info.NameOf(match.Key);
                double ratio = info.Duration > 0 ? Math.Clamp(dur / info.Duration, 0, 1) : 1;
                estBytes = (long)((match.Value + info.AudioSize) * ratio);
            }
        }
        else if (pickedHeight == 0 && info is { Heights.Count: > 0 })
        {
            actualHeight = info.NameOf(info.Heights.Max());
        }

        int capH = ShrinkDownloadHeight(targetSizeMb, dur, pickedHeight);
        int outH = actualHeight > 0 ? Math.Min(maxH, actualHeight) : maxH;
        var outLabel = DownloadOptions.QualityLabel(outH);
        long limit = (long)targetSizeMb * 1_000_000;
        if (capH > 0 && actualHeight > capH)
            return ($"Will download at up to {DownloadOptions.QualityLabel(capH)} to save data, then fit under {DownloadOptions.SizeText(targetSizeMb)} MP4 (up to {outLabel}).", false);
        if (estBytes > limit)
            return ($"Will re-encode to MP4 (up to {outLabel}) to fit under {DownloadOptions.SizeText(targetSizeMb)}.", false);
        return ($"Files over {DownloadOptions.SizeText(targetSizeMb)} are re-encoded to MP4 (up to {outLabel}); smaller files stay as downloaded.", false);
    }

    /// <summary>Re-encodes a video (H.264 + AAC in MP4, two passes) so it fits in Options.TargetSizeMB.
    /// The picture gets smaller when the size leaves little room per second. A file that already fits is kept as it is.</summary>
    /// <param name="fromMenu">A copy asked for from the menu: a video that already fits is reported, not kept as it is.</param>
    public static async Task ShrinkAsync(DownloadItem it, string source, bool keepSource, CancellationToken ct, bool fromMenu = false)
    {
        if (Runner != null) await Runner.Ready.WaitAsync(ct); // phone: ffmpeg's libraries may still be unpacking
        var ff = Ffmpeg ?? throw new InvalidOperationException("Making a video smaller needs the converter (ffmpeg). Open Settings → Download engine to add it.");
        // Sites differ on what "10 MB" means; 1 MB = 1,000,000 bytes is under the limit either way.
        long limit = (long)it.Options.TargetSizeMB * 1_000_000;
        long size = new FileInfo(source).Length;
        if (size <= limit)
        {
            // Already small enough. From the menu, say so instead of making a copy.
            if (fromMenu) throw new InvalidOperationException($"This video is already under {DownloadOptions.SizeText(it.Options.TargetSizeMB)} ({Fmt.Bytes(size)}).");
            it.FilePath = source; it.TotalBytes = size;
            return;
        }

        it.Phase = "shrinking"; it.Progress = 0; it.Speed = 0; it.Eta = -1;
        var (duration, hasAudio, height, textSubs) = await ProbeAsync(ff, source, ct);
        if (duration <= 0) throw new InvalidOperationException("Couldn't tell how long this video is, so it can't be fitted to a size.");

        var dir = Path.GetDirectoryName(Path.GetFullPath(source))!;
        var name = ShortForCopy(Path.GetFileNameWithoutExtension(source));
        var pathCmp = Platform.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // A copy from the menu gets its own name; after a download it simply replaces the big file.
        var baseName = keepSource ? $"{name} ({DownloadOptions.SizeText(it.Options.TargetSizeMB)})" : name;
        var target = Path.Combine(dir, baseName + ".mp4");
        for (int n = 2; File.Exists(target) && (keepSource || !string.Equals(Path.GetFullPath(target), Path.GetFullPath(source), pathCmp)); n++)
            target = Path.Combine(dir, $"{baseName} ({n}).mp4");
        var passLog = Path.Combine(Path.GetTempPath(), "clipharbor-" + it.Id);

        if (ComputeShrinkBitrates(limit, duration, hasAudio, 0.96).videoKbps < 60)
            throw new InvalidOperationException($"This video is too long to look OK in {DownloadOptions.SizeText(it.Options.TargetSizeMB)}. Try downloading only part of it, or a bigger size.");

        var hw = Settings.HardwareEncoding ? await DetectHwEncoderAsync(ff, ct) : null;
        var tmp = ReserveTempFile(dir, ".clipharbor-shrink-", ".mp4");
        try
        {
            bool fitted = false;
            if (hw != null)
            {
                // Single-pass GPU VBR: much faster than two-pass CPU. Start with a slightly tighter margin (93%)
                // so single-pass rate control lands under the limit on the first try. If the GPU rejects this
                // video (e.g. session limit, odd frame size) or still overshoots, fall back to libx264 below.
                double budget = 0.93;
                try
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        var (videoKbps, audioKbps) = ComputeShrinkBitrates(limit, duration, hasAudio, budget);
                        if (videoKbps < 60) break;
                        int maxH = ShrinkHeightForBitrate(videoKbps);
                        if (height > 0) maxH = Math.Min(maxH, height);
                        var vf = ShrinkScale(maxH);
                        var args = new List<string>
                        {
                            "-hide_banner", "-nostdin", "-y", "-i", source, "-map", "0:V:0", "-vf", vf,
                            "-c:v", hw.Codec,
                        };
                        args.AddRange(hw.ExtraArgs);
                        args.AddRange(new[]
                        {
                            "-b:v", videoKbps + "k", "-maxrate", (int)(videoKbps * 1.25) + "k", "-bufsize", videoKbps * 2 + "k",
                            "-pix_fmt", hw.PixFmt,
                        });
                        if (hasAudio) args.AddRange(new[] { "-map", "0:a:0", "-c:a", "aac", "-b:a", audioKbps + "k", "-ac", "2" }); else args.Add("-an");
                        AddSubtitleArgs(args, textSubs);
                        args.AddRange(new[] { "-movflags", "+faststart", "-map_metadata", "0", "-progress", "pipe:1", "-nostats", "-f", "mp4", tmp });
                        await RunFfmpegAsync(ff, args, duration, 0, 1, it, ct);

                        var got = File.Exists(tmp) ? new FileInfo(tmp).Length : 0;
                        if (got > 0 && got <= limit) { fitted = true; break; }
                        if (attempt == 0 && got > 0) budget *= 0.85 * limit / got;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                if (!fitted)
                {
                    try { File.Delete(tmp); } catch { }
                    it.Progress = 0;
                }
            }

            if (!fitted)
            {
                // Leave about 4% for the MP4 container; try once more with less if the first result is still too big.
                double budget = 0.96;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    var (videoKbps, audioKbps) = ComputeShrinkBitrates(limit, duration, hasAudio, budget);
                    if (videoKbps < 60)
                        throw new InvalidOperationException($"This video is too long to look OK in {DownloadOptions.SizeText(it.Options.TargetSizeMB)}. Try downloading only part of it, or a bigger size.");
                    // Fewer pixels when there's little room per second keeps it sharp instead of blocky.
                    int maxH = ShrinkHeightForBitrate(videoKbps);
                    if (height > 0) maxH = Math.Min(maxH, height);
                    var vf = ShrinkScale(maxH);
                    // 0:V is the video itself, not an embedded cover picture.
                    var common = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", source, "-map", "0:V:0", "-vf", vf, "-c:v", "libx264", "-preset", "medium",
                        "-pix_fmt", "yuv420p",
                        "-b:v", videoKbps + "k", "-maxrate", (int)(videoKbps * 1.4) + "k", "-bufsize", videoKbps * 2 + "k", "-passlogfile", passLog, "-progress", "pipe:1", "-nostats" };

                    // -pass:v, not -pass: only the picture uses two passes (the sound and subtitles have no first-pass log).
                    var pass1 = new List<string>(common) { "-pass:v", "1", "-an", "-sn", "-f", "null", "-" };
                    await RunFfmpegAsync(ff, pass1, duration, 0, 0.5, it, ct);
                    var pass2 = new List<string>(common) { "-pass:v", "2" };
                    if (hasAudio) pass2.AddRange(new[] { "-map", "0:a:0", "-c:a", "aac", "-b:a", audioKbps + "k", "-ac", "2" }); else pass2.Add("-an");
                    AddSubtitleArgs(pass2, textSubs);
                    pass2.AddRange(new[] { "-movflags", "+faststart", "-map_metadata", "0", "-f", "mp4", tmp });
                    await RunFfmpegAsync(ff, pass2, duration, 0.5, 0.5, it, ct);

                    if (new FileInfo(tmp).Length <= limit) break;
                    if (attempt == 1) throw new InvalidOperationException($"Couldn't get this video under {DownloadOptions.SizeText(it.Options.TargetSizeMB)}. Try a bigger size or only part of it.");
                    budget *= 0.85 * limit / new FileInfo(tmp).Length;
                }
            }
            bool samePath = !keepSource && string.Equals(Path.GetFullPath(target), Path.GetFullPath(source), pathCmp);
            if (samePath)
            {
                // Replace source atomically in one filesystem operation so a failed move never loses the source.
                File.Move(tmp, target, true);
            }
            else
            {
                // Commit the output to a free path first; only remove the source once the new file is safely in place.
                for (int n = 2; ; n++)
                {
                    try { File.Move(tmp, target); break; }
                    catch (IOException) when (File.Exists(target) && n < 1000) { target = Path.Combine(dir, $"{baseName} ({n}).mp4"); }
                }
                if (!keepSource) try { File.Delete(source); } catch { }
            }
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
            foreach (var f in Directory.EnumerateFiles(Path.GetTempPath(), "clipharbor-" + it.Id + "*")) try { File.Delete(f); } catch { }
        }
        it.FilePath = target;
        it.TotalBytes = new FileInfo(target).Length;
        it.Progress = 1; it.Phase = "";
    }

    /// <summary>Atomically reserves a unique temporary file in <paramref name="dir"/> so ffmpeg never collides
    /// with or deletes an unrelated file.</summary>
    static string ReserveTempFile(string dir, string prefix, string ext)
    {
        for (int i = 0; i < 100; i++)
        {
            var path = Path.Combine(dir, $"{prefix}{Guid.NewGuid().ToString("N")[..12]}{ext}");
            try { using var _ = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); return path; }
            catch (IOException) when (File.Exists(path)) { }
        }
        throw new IOException("Couldn't create a temporary file in " + dir);
    }

    static (int videoKbps, int audioKbps) ComputeShrinkBitrates(long limit, double duration, bool hasAudio, double budget)
    {
        double totalKbps = limit * 8 * budget / 1000 / duration;
        int audioKbps = !hasAudio ? 0 : totalKbps > 1000 ? 128 : totalKbps > 400 ? 96 : totalKbps > 160 ? 64 : 32;
        return ((int)(totalKbps - audioKbps), audioKbps);
    }

    sealed record HwEncoder(string Codec, string PixFmt, string[] ExtraArgs);

    static readonly SemaphoreSlim HwProbeLock = new(1, 1);
    static string? _hwProbedPath;
    static HwEncoder? _hwEncoder;

    /// <summary>Probes once per ffmpeg binary for a working hardware H.264 encoder (NVENC, Quick Sync, AMF,
    /// VideoToolbox) by encoding a single test frame. Returns null if none work (falls back to libx264).</summary>
    static async Task<HwEncoder?> DetectHwEncoderAsync(string ff, CancellationToken ct)
    {
        if (Platform.IsAndroid || Runner != null) return null;
        lock (ToolLock)
            if (string.Equals(_hwProbedPath, ff, StringComparison.Ordinal)) return _hwEncoder;

        await HwProbeLock.WaitAsync(ct);
        try
        {
            lock (ToolLock)
                if (string.Equals(_hwProbedPath, ff, StringComparison.Ordinal)) return _hwEncoder;

            HwEncoder[] candidates = Platform.IsWindows
                ? new HwEncoder[]
                {
                    new("h264_nvenc", "yuv420p", new[] { "-preset", "p4", "-rc", "vbr", "-multipass", "qres" }),
                    new("h264_nvenc", "yuv420p", new[] { "-preset", "p4", "-rc", "vbr" }),
                    new("h264_qsv",   "nv12",    new[] { "-preset", "medium" }),
                    new("h264_amf",   "yuv420p", new[] { "-quality", "balanced", "-rc", "vbr_peak" }),
                }
                : Platform.IsMac
                ? new HwEncoder[]
                {
                    new("h264_videotoolbox", "yuv420p", Array.Empty<string>()),
                }
                : new HwEncoder[]
                {
                    new("h264_nvenc", "yuv420p", new[] { "-preset", "p4", "-rc", "vbr", "-multipass", "qres" }),
                    new("h264_nvenc", "yuv420p", new[] { "-preset", "p4", "-rc", "vbr" }),
                    new("h264_qsv",   "nv12",    new[] { "-preset", "medium" }),
                };

            HwEncoder? found = null;
            foreach (var enc in candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (await ProbeHwEncoderAsync(ff, enc, ct)) { found = enc; break; }
            }
            lock (ToolLock) { _hwProbedPath = ff; _hwEncoder = found; }
            return found;
        }
        finally { HwProbeLock.Release(); }
    }

    static async Task<bool> ProbeHwEncoderAsync(string ff, HwEncoder enc, CancellationToken ct)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=256x256:d=0.1:r=10",
            "-frames:v", "1",
            "-c:v", enc.Codec,
        };
        args.AddRange(enc.ExtraArgs);
        args.AddRange(new[] { "-b:v", "1000k", "-maxrate", "1250k", "-bufsize", "2000k", "-pix_fmt", enc.PixFmt, "-f", "null", "-" });
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(5000);
            using var p = Process.Start(Psi(ff, args));
            if (p == null) return false;
            using var reg = timeout.Token.Register(() => { try { p.Kill(true); } catch { } });
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(o, e);
            return p.ExitCode == 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    /// <summary>Maps all text subtitle tracks from input 0 into MP4-compatible mov_text.</summary>
    static void AddSubtitleArgs(List<string> args, List<int> textSubs)
    {
        if (textSubs.Count == 0) return;
        foreach (var idx in textSubs) { args.Add("-map"); args.Add($"0:s:{idx}"); }
        args.Add("-c:s"); args.Add("mov_text");
    }

    /// <summary>Length in seconds, whether there's sound, picture height, and 0-based indices of text subtitle
    /// tracks (that MP4's mov_text can carry), read from ffmpeg's description of the file.</summary>
    static async Task<(double duration, bool audio, int height, List<int> textSubs)> ProbeAsync(string ff, string file, CancellationToken ct)
    {
        using var p = Process.Start(Psi(ff, new[] { "-hide_banner", "-nostdin", "-i", file }))!;
        _ = p.StandardOutput.ReadToEndAsync(ct);
        var text = await p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        double d = 0; int h = 0;
        var m = System.Text.RegularExpressions.Regex.Match(text, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
        if (m.Success) d = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        var v = System.Text.RegularExpressions.Regex.Match(text, @"Stream #.*Video:.*?, (\d{2,5})x(\d{2,5})");
        if (v.Success) h = int.Parse(v.Groups[2].Value);
        var textSubs = new List<int>();
        int subIdx = 0;
        foreach (System.Text.RegularExpressions.Match sm in System.Text.RegularExpressions.Regex.Matches(text, @"Stream #0:\d+[^\r\n]*?:\s*Subtitle:\s*([a-zA-Z0-9_]+)"))
        {
            var codec = sm.Groups[1].Value.ToLowerInvariant();
            if (codec is not ("dvd_subtitle" or "hdmv_pgs_subtitle" or "dvb_subtitle" or "xsub" or "pgssub" or "vobsub" or "dvb_teletext" or "unknown" or "none"))
                textSubs.Add(subIdx);
            subIdx++;
        }
        return (d, text.Contains("Audio:"), h, textSubs);
    }

    /// <summary>Runs ffmpeg with -progress pipe:1, reporting progress from <paramref name="from"/> over <paramref name="span"/>.</summary>
    static async Task RunFfmpegAsync(string ff, List<string> args, double duration, double from, double span, DownloadItem it, CancellationToken ct)
    {
        var err = new StringBuilder();
        using var p = Process.Start(Psi(ff, args))!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var errTask = Task.Run(async () => { string? l; while ((l = await p.StandardError.ReadLineAsync()) != null) lock (err) err.AppendLine(l); });
        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us) && duration > 0)
                it.Progress = from + span * Math.Clamp(us / 1e6 / duration, 0, 1);
        await p.WaitForExitAsync();
        await errTask;
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0) { string e; lock (err) e = err.ToString(); throw new InvalidOperationException("Couldn't make the video smaller: " + CleanError(e)); }
    }

    /// <summary>Downloads without sign-in unless this item needed it before; if the site asks for sign-in, tries once more with it.</summary>
    static async Task YtDlpDownloadAsync(DownloadItem it, CancellationToken ct, string? folderOverride = null)
    {
        var started = DateTime.UtcNow;
        var preSubs = folderOverride == null && it.Options.Subtitles ? SnapshotSubtitles(TargetFolder(it)) : null;
        try { await YtDlpWithSignInAsync(it, ct, folderOverride); }
        catch (Exception e) when (!ct.IsCancellationRequested && folderOverride == null && OthersFile(it, e.Message.Contains("Permission denied")) is { } other)
        {
            RemoveLeftovers(other, started);
            await AgainUnderFreeName(it, other, ct);
            RecordNewSubtitles(it, preSubs, started);
            return;
        }
        if (folderOverride == null && OthersFile(it, false) is { } skipped) { RemoveLeftovers(skipped, started); await AgainUnderFreeName(it, skipped, ct); }
        if (folderOverride == null) RecordNewSubtitles(it, preSubs, started);
    }

    static Dictionary<string, DateTime> SnapshotSubtitles(string dir)
    {
        var map = new Dictionary<string, DateTime>(Platform.IsLinux ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(dir)) return map;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                if (IsSubtitleExt(Path.GetExtension(f).ToLowerInvariant()))
                    map[Path.GetFullPath(f)] = File.GetLastWriteTimeUtc(f);
        }
        catch { }
        return map;
    }

    static void RecordNewSubtitles(DownloadItem it, Dictionary<string, DateTime>? preSubs, DateTime started)
    {
        if (!it.Options.Subtitles || string.IsNullOrEmpty(it.FilePath) || !File.Exists(it.FilePath)) return;
        var dir = Path.GetDirectoryName(Path.GetFullPath(it.FilePath));
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var stem = Path.GetFileNameWithoutExtension(it.FilePath);
        var cmp = Platform.IsLinux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool sameDir = SamePath(dir, TargetFolder(it));
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (!IsSubtitleExt(Path.GetExtension(f).ToLowerInvariant())) continue;
                var name = Path.GetFileName(f);
                if (!(name.Length > stem.Length && name.StartsWith(stem, cmp) && name[stem.Length] == '.')) continue;
                var full = Path.GetFullPath(f);
                var mtime = File.GetLastWriteTimeUtc(full);
                if (preSubs != null && preSubs.TryGetValue(full, out var prev) && prev == mtime) continue;
                if (!sameDir && mtime < started.AddSeconds(-2)) continue;
                it.SavedSidecarSubtitles = true;
                if (!it.SubtitleFiles.Any(p => SamePath(p, full))) it.SubtitleFiles.Add(full);
            }
        }
        catch { }
    }

    static bool IsMatchingSidecarFor(string subPath, string videoPath)
    {
        if (string.IsNullOrEmpty(subPath) || string.IsNullOrEmpty(videoPath) || !File.Exists(subPath)) return false;
        if (!IsSubtitleExt(Path.GetExtension(subPath).ToLowerInvariant())) return false;
        var vDir = Path.GetDirectoryName(Path.GetFullPath(videoPath));
        var sDir = Path.GetDirectoryName(Path.GetFullPath(subPath));
        if (string.IsNullOrEmpty(vDir) || string.IsNullOrEmpty(sDir) || !SamePath(vDir, sDir)) return false;
        var stem = Path.GetFileNameWithoutExtension(videoPath);
        var name = Path.GetFileName(subPath);
        var cmp = Platform.IsLinux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return name.Length > stem.Length && name.StartsWith(stem, cmp) && name[stem.Length] == '.';
    }

    static bool HasMatchingSidecarSubtitle(string videoPath)
    {
        if (string.IsNullOrEmpty(videoPath) || !File.Exists(videoPath)) return false;
        var dir = Path.GetDirectoryName(Path.GetFullPath(videoPath));
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
                if (IsMatchingSidecarFor(f, videoPath)) return true;
        }
        catch { }
        return false;
    }

    /// <summary>Inspects <paramref name="file"/> with ffmpeg and returns true if it contains a subtitle stream,
    /// false if ffmpeg parsed the container and found none, or null if ffmpeg couldn't inspect it.</summary>
    static async Task<bool?> ProbeHasSubtitleStreamAsync(string ff, string file, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(5000);
            using var p = Process.Start(Psi(ff, new[] { "-hide_banner", "-nostdin", "-i", file }));
            if (p == null) return null;
            using var reg = timeout.Token.Register(() => { try { p.Kill(true); } catch { } });
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync(timeout.Token);
            var text = await errTask;
            try { await outTask; } catch { }
            if (!text.Contains("Input #0,", StringComparison.Ordinal)) return null;
            return Regex.IsMatch(text, @"Stream #0:\d+[^\r\n]*?:\s*Subtitle:");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    /// <summary>True when <paramref name="it"/> actually ended up with saved subtitles (sidecar file or embedded stream).</summary>
    static async Task<bool> DetectSavedSubtitlesAsync(DownloadItem it, CancellationToken ct)
    {
        if (!it.Options.Subtitles || it.Options.Kind != MediaKind.Video || it.Direct) return false;
        if (it.SavedSidecarSubtitles) return true;
        if (string.IsNullOrEmpty(it.FilePath) || !File.Exists(it.FilePath)) return false;
        if (it.AlreadyThere.Length > 0 && HasMatchingSidecarSubtitle(it.FilePath)) return true;
        if (it.Options.EmbedSubtitles)
        {
            if (Ffmpeg is { } ff)
            {
                var probed = await ProbeHasSubtitleStreamAsync(ff, it.FilePath, ct);
                if (probed.HasValue) return probed.Value;
            }
            return it.EmbeddedSubtitlesReported;
        }
        return false;
    }

    /// <summary>The thumbnail and notes this run wrote next to a file it then couldn't use.</summary>
    static void RemoveLeftovers(string other, DateTime since)
    {
        var stem = Path.Combine(Path.GetDirectoryName(other) ?? "", Path.GetFileNameWithoutExtension(other));
        foreach (var ext in new[] { ".webp", ".jpg", ".png", ".meta", ".part", ".ytdl" })
            try { if (File.Exists(stem + ext) && File.GetLastWriteTimeUtc(stem + ext) >= since.AddSeconds(-2)) File.Delete(stem + ext); }
            catch { } // not ours: leave it
    }

    /// <summary>A file with this download's name that ClipHarbor isn't allowed to open, so yt-dlp skipped the download
    /// as "already downloaded" and then couldn't finish it ("Permission denied"). On Android that's a file left in
    /// Download/ClipHarbor by an earlier install of ClipHarbor (or another app); opening or sharing it would fail too.</summary>
    /// <param name="guess">Also look for the name yt-dlp gives this title (on Android its own output doesn't come through).</param>
    static string? OthersFile(DownloadItem it, bool guess)
    {
        var paths = new List<string> { it.AlreadyThere, it.FilePath };
        if (guess)
        {
            var folder = string.IsNullOrWhiteSpace(it.Options.Folder) ? AppState.DefaultFolder() : it.Options.Folder;
            if (it.Options.PlaylistSubfolder && !string.IsNullOrWhiteSpace(it.Playlist)) folder = Path.Combine(folder, SafeName(it.Playlist));
            var stem = it.FileName.Length > 0 ? SafeName(it.FileName) : YtDlpName(it.Title);
            if (it.FileName.Length == 0 && !Platform.IsWindows) // as --trim-filenames does (it counts characters)
                stem = string.Concat(stem.EnumerateRunes().Take(YtDlpNameChars(it)).Select(r => r.ToString()));
            // Android doesn't list other apps' files in a folder, but tells whether a named one is there.
            if (stem.Length > 0)
                foreach (var ext in GuessExts.Prepend(it.Options.Format).Distinct())
                    paths.Add(Path.Combine(folder, stem + "." + ext));
        }
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
            try { using var f = File.OpenRead(path); }
            catch (UnauthorizedAccessException) { return path; }
            catch (IOException) { } // e.g. open in a player on Windows: that's still ours
        }
        return null;
    }

    /// <summary>A title as yt-dlp writes it into a file name: characters that aren't allowed become look-alikes.</summary>
    static string YtDlpName(string title) =>
        title.Replace('/', '⧸').Replace('\\', '⧹').Replace(':', '：').Replace('*', '＊').Replace('?', '？')
             .Replace('"', '＂').Replace('<', '＜').Replace('>', '＞').Replace('|', '｜').Trim();

    /// <summary>The kinds of file a download can end up as, for looking up a name directly.</summary>
    static readonly string[] GuessExts = { "mp4", "mkv", "webm", "mp3", "m4a", "opus", "flac", "ogg", "mov", "gif", "webp" };

    /// <summary>"Name (2)", or the next number no file in the folder uses yet. The name is shortened first so the
    /// number always fits in SafeName's limit (otherwise it was cut off, and the same taken name came back forever).
    /// Each name is also looked up directly, because Android doesn't list files left by an earlier install.</summary>
    public static string FreeName(string dir, string name)
    {
        var stem = SafeName(name);
        var fit = Fit(stem, NameLimit - 10, NameBytes - 10);
        if (fit.Length < stem.Length)
        {
            stem = fit.TrimEnd(' ', '.');
            if (stem.Length == 0) stem = "download";
        }
        for (int n = 2; ; n++)
        {
            var free = $"{stem} ({n})";
            bool taken = Directory.Exists(dir) &&
                (Directory.EnumerateFiles(dir, free + ".*").Any() || GuessExts.Any(e => File.Exists(Path.Combine(dir, free + "." + e))));
            if (!taken || n >= 9999) return free;
        }
    }

    /// <summary>Downloads once more as "Title (2)" (or the next free number) next to the file it can't use.</summary>
    static async Task AgainUnderFreeName(DownloadItem it, string other, CancellationToken ct)
    {
        it.FileName = FreeName(Path.GetDirectoryName(other) ?? "", Path.GetFileNameWithoutExtension(other));
        it.FilePath = ""; it.AlreadyThere = "";
        it.Progress = 0; it.DoneBytes = 0; it.Phase = "";
        await YtDlpWithSignInAsync(it, ct);
    }

    static async Task YtDlpWithSignInAsync(DownloadItem it, CancellationToken ct, string? folderOverride = null)
    {
        bool skipPremium = it.SkipPremiumAudio;
        it.SkipPremiumAudio = false;
        if (!skipPremium || it.Options.Kind == MediaKind.Animation) it.AudioFallback = AudioFallbackKind.None;
        if (!skipPremium && it.Options.Kind != MediaKind.Animation && UsePremiumAudio(it.Url))
        {
            it.AudioFallback = await RunPremiumAsync((signedIn, clients) => YtDlpOnceAsync(it, signedIn, ct, folderOverride, clients), it.UseSignIn, ct);
            return;
        }
        bool signIn = it.UseSignIn && BrowserChosen;
        try { await YtDlpOnceAsync(it, signIn, ct, folderOverride); }
        catch (SignInNeededException e) when (!signIn && BrowserChosen && e.Problem == SignInProblem.SiteWantsSignIn && !ct.IsCancellationRequested)
        {
            it.UseSignIn = true;
            it.Progress = 0; it.Phase = "";
            await YtDlpOnceAsync(it, true, ct, folderOverride);
        }
    }

    static async Task YtDlpOnceAsync(DownloadItem it, bool signIn, CancellationToken ct, string? folderOverride = null, bool premiumClients = false)
    {
        await EnsureJsRuntimesAsync(ct);
        Directory.CreateDirectory(folderOverride ?? TargetFolder(it));
        bool seenStream = false, streamIsAudio = false;
        string lastFormatId = "";
        long lastExactTotal = 0, streamDone = 0;
        double streamProgress = 0;
        it.AlreadyThere = "";
        it.EmbeddedSubtitlesReported = false;
        if (Runner != null)
        {
            var (code, o, e) = await Runner.RunAsync(BuildDownloadArgs(it, signIn, folderOverride, premiumClients), line => OnLine(line), ct);
            ct.ThrowIfCancellationRequested();
            // (On Android only progress lines come through while it runs; the rest is in the output.)
            foreach (var l in o.Split('\n'))
            {
                var t = l.Trim();
                if (AlreadyDownloaded(t) is { } there) it.AlreadyThere = there;
                else if (t.StartsWith("[EmbedSubtitle] Embedding subtitles", StringComparison.OrdinalIgnoreCase)) it.EmbeddedSubtitlesReported = true;
            }
            if (code != 0) throw Fail(e, signIn);
            // In case the lines didn't all come through while it ran.
            foreach (var l in o.Split('\n')) if (l.StartsWith("@@F ")) it.FilePath = l[4..].Trim();
            if (!string.IsNullOrEmpty(it.FilePath) && File.Exists(it.FilePath)) it.TotalBytes = new FileInfo(it.FilePath).Length;
            return;
        }
        var exe = YtDlp ?? throw new InvalidOperationException(MissingCustomEngine
            ? "The custom engine file wasn't found. Fix or clear the path in Settings."
            : "The download engine isn't installed. Open Settings → Engine & About to install it.");
        var dlArgs = BuildDownloadArgs(it, signIn, folderOverride, premiumClients);
        var psi = Psi(exe, dlArgs);
        using var p = Process.Start(psi)!;
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var err = new StringBuilder();
        var errTask = Task.Run(async () =>
        {
            string? l;
            while ((l = await p.StandardError.ReadLineAsync()) != null) lock (err) { err.AppendLine(l); }
        });
        string? line;
        while ((line = await p.StandardOutput.ReadLineAsync()) != null) OnLine(line);
        await p.WaitForExitAsync();
        await errTask;
        ct.ThrowIfCancellationRequested();
        if (p.ExitCode != 0)
        {
            string e; lock (err) e = err.ToString();
            if (UnsupportedOption(e) is { } opt && dlArgs.Contains(opt))
            {
                MarkUnsupported(opt);
                await YtDlpOnceAsync(it, signIn, ct, folderOverride, premiumClients);
                return;
            }
            throw Fail(e, signIn);
        }
        if (!string.IsNullOrEmpty(it.FilePath) && File.Exists(it.FilePath))
            it.TotalBytes = new FileInfo(it.FilePath).Length;

        // One line of yt-dlp's output: progress, the finished file, or a processing step.
        void OnLine(string line)
        {
            int at = line.IndexOf("@@P ", StringComparison.Ordinal);
            if (at >= 0)
            {
                var parts = line[(at + 4)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                long done = ParseL(parts, 0), exactTotal = ParseL(parts, 1), est = ParseL(parts, 2);
                double speed = ParseD(parts, 3), eta = ParseD(parts, 4);
                long fragIdx = ParseL(parts, 5), fragCnt = ParseL(parts, 6);
                string vcodec = parts.Length > 7 ? parts[7] : "";
                string formatId = parts.Length > 8 ? parts[8] : "";
                if (formatId.Equals("NA", StringComparison.OrdinalIgnoreCase)) formatId = "";
                bool isAudio = it.Options.Kind == MediaKind.Video && vcodec.Equals("none", StringComparison.OrdinalIgnoreCase);

                bool newFormat = formatId.Length > 0 && lastFormatId.Length > 0 && !string.Equals(formatId, lastFormatId, StringComparison.Ordinal);
                bool newExact = exactTotal > 0 && lastExactTotal > 0 && exactTotal != lastExactTotal && done < exactTotal / 10;
                if (seenStream && (newFormat || isAudio != streamIsAudio || newExact))
                {
                    streamProgress = 0;
                    streamDone = 0;
                    lastExactTotal = 0;
                }
                seenStream = true;
                streamIsAudio = isAudio;
                if (formatId.Length > 0) lastFormatId = formatId;
                if (exactTotal > 0) lastExactTotal = exactTotal;

                long total = exactTotal > 0 ? exactTotal : est;
                // Fragmented streams (DASH/HLS) revise total_bytes_estimate up and down as scene bitrates vary,
                // and concurrent fragments (-N) can report slightly out of order; prefer fragment count when
                // exact total_bytes is unavailable, and keep progress monotonic within each stream.
                // An estimate no bigger than what has arrived says nothing yet: the first line of a stream in
                // pieces is "1024 bytes of 1024" (YouTube's 4K HLS), which would otherwise pin the bar at 99%.
                double p = exactTotal > 0 ? Math.Clamp((double)done / exactTotal, 0, 1)
                    : fragCnt >= 4 && fragIdx > 0 ? Math.Clamp((double)fragIdx / fragCnt, 0, 1)
                    : est > done ? Math.Clamp((double)done / est, 0, 0.99)
                    : 0;
                streamProgress = Math.Max(streamProgress, p);
                streamDone = Math.Max(streamDone, done);

                it.DoneBytes = streamDone;
                if (total > 0) it.TotalBytes = total;
                it.Progress = streamProgress;
                it.Speed = speed; it.Eta = eta > 0 ? eta : -1;
                it.Phase = isAudio ? "audio" : "";
                // On Android the "[Merger]"/"[ExtractAudio]" lines don't come through, so a finished
                // part counts as "finishing up" until the next part's progress arrives.
                if (Runner != null && total > 0 && done >= total) it.Phase = "processing";
            }
            else if (line.StartsWith("[download] Destination:", StringComparison.Ordinal))
            {
                streamProgress = 0;
                streamDone = 0;
                lastExactTotal = 0;
            }
            else if (line.StartsWith("@@F "))
            {
                it.FilePath = line[4..].Trim();
            }
            else if (AlreadyDownloaded(line) is { } there)
            {
                it.AlreadyThere = there;
            }
            else if (line.StartsWith("[Merger]") || line.StartsWith("[ExtractAudio]") || line.StartsWith("[VideoRemuxer]") || line.StartsWith("[VideoConvertor]") || line.StartsWith("[EmbedSubtitle]"))
            {
                it.Phase = "processing"; it.Progress = 1;
                if (line.StartsWith("[EmbedSubtitle] Embedding subtitles", StringComparison.OrdinalIgnoreCase))
                    it.EmbeddedSubtitlesReported = true;
            }
        }
    }

    /// <summary>The file in yt-dlp's "[download] /path/Title.mp4 has already been downloaded", or null.</summary>
    static string? AlreadyDownloaded(string line)
    {
        const string start = "[download] ", end = " has already been downloaded";
        return line.StartsWith(start) && line.EndsWith(end) ? line[start.Length..^end.Length] : null;
    }

    // ---------- GIF / WebP ----------

    /// <summary>Turns a video into an endlessly looping GIF or animated WebP next to it, with progress.</summary>
    public static async Task MakeAnimationAsync(DownloadItem it, string source, bool keepSource, CancellationToken ct)
    {
        if (Runner != null) await Runner.Ready.WaitAsync(ct); // phone: ffmpeg's libraries may still be unpacking
        var ff = Ffmpeg ?? throw new InvalidOperationException("Making GIF or WebP files needs the converter (ffmpeg). Open Settings → Download engine to add it.");
        var o = it.Options;
        bool webp = o.Format == "webp";
        var ext = webp ? ".webp" : ".gif";
        var dir = Path.GetDirectoryName(Path.GetFullPath(source))!;
        var name = ShortForCopy(Path.GetFileNameWithoutExtension(source));
        var target = Path.Combine(dir, name + ext);
        for (int n = 2; File.Exists(target); n++) target = Path.Combine(dir, $"{name} ({n}){ext}");
        var tmp = ReserveTempFile(dir, ".clipharbor-anim-", ext);

        try
        {
            var scale = o.AnimationWidth > 0 ? $"scale='min({o.AnimationWidth},iw)':-2:flags=lanczos" : "scale=iw:-2:flags=lanczos";
            var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", source, "-an", "-progress", "pipe:1", "-nostats" };
            if (webp)
                args.AddRange(new[] { "-vf", $"fps=20,{scale}", "-c:v", "libwebp_anim", "-lossless", "0", "-quality", "75", "-compression_level", "4", "-loop", "0", "-f", "webp" });
            else
                // A colour palette made from this clip keeps GIFs sharp and small.
                args.AddRange(new[] { "-vf", $"fps=15,{scale},split[a][b];[a]palettegen=stats_mode=diff[p];[b][p]paletteuse=dither=bayer:bayer_scale=4:diff_mode=rectangle", "-loop", "0", "-f", "gif" });
            args.Add(tmp);

            it.Phase = "converting"; it.Progress = 0; it.Speed = 0; it.Eta = -1;
            double duration = it.DurationSeconds;
            var err = new StringBuilder();
            using var p = Process.Start(Psi(ff, args))!;
            using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
            var errTask = Task.Run(async () =>
            {
                string? l;
                while ((l = await p.StandardError.ReadLineAsync()) != null)
                {
                    lock (err) err.AppendLine(l);
                    var m = System.Text.RegularExpressions.Regex.Match(l, @"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)");
                    if (m.Success && duration <= 0)
                        duration = int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
                }
            });
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            {
                if (line.StartsWith("out_time_us=") && long.TryParse(line[12..], out var us) && duration > 0)
                    it.Progress = Math.Clamp(us / 1e6 / duration, 0, 1);
            }
            await p.WaitForExitAsync();
            await errTask;
            if (ct.IsCancellationRequested || p.ExitCode != 0)
            {
                ct.ThrowIfCancellationRequested();
                string e; lock (err) e = err.ToString();
                if (!e.Contains("Video:"))
                    throw new InvalidOperationException("That file has no picture, so it can't be turned into a " + (webp ? "WebP." : "GIF."));
                throw new InvalidOperationException("Couldn't make the " + (webp ? "WebP" : "GIF") + ": " + CleanError(e));
            }
            for (int n = 2; ; n++)
            {
                try { File.Move(tmp, target); break; }
                catch (IOException) when (File.Exists(target) && n < 1000) { target = Path.Combine(dir, $"{name} ({n}){ext}"); }
            }
            if (!keepSource) try { File.Delete(source); } catch { }
        }
        finally { try { File.Delete(tmp); } catch { } }
        it.FilePath = target;
        it.TotalBytes = new FileInfo(target).Length;
        it.Progress = 1; it.Phase = "";
    }

    static long ParseL(string[] p, int i) => i < p.Length && double.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (long)v : 0;
    static double ParseD(string[] p, int i) => i < p.Length && double.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    static async Task DirectDownloadAsync(DownloadItem it, CancellationToken ct, string? folderOverride = null)
    {
        it.AlreadyThere = "";
        var folder = folderOverride ?? (string.IsNullOrWhiteSpace(it.Options.Folder) ? AppState.DefaultFolder() : it.Options.Folder);
        Directory.CreateDirectory(folder);
        var name = SafeName(string.IsNullOrWhiteSpace(it.Title) ? "download" : it.Title);
        // "Trailer v1.2" has a dot but no real file type, so only trust known media endings.
        var ending = IsMediaExt(Path.GetExtension(name)) ? Path.GetExtension(name) : "";
        if (ending.Length == 0) try { ending = Path.GetExtension(new Uri(it.Url).AbsolutePath); } catch { }
        if (it.FileName.Length > 0) name = SafeName(it.FileName) + ending;
        else if (!IsMediaExt(Path.GetExtension(name))) name += ending;
        var target = folderOverride != null
            ? Path.Combine(folder, !string.IsNullOrEmpty(it.FilePath) ? Path.GetFileName(it.FilePath)
                : !string.IsNullOrEmpty(it.RedownloadTarget) ? Path.GetFileName(it.RedownloadTarget)
                : name)
            : string.IsNullOrEmpty(it.FilePath) ? Path.Combine(folder, name) : it.FilePath;
        // Each download keeps its own partial file, so two that want the same name can't write into one.
        var part = $"{target}.{it.Id[..Math.Min(8, it.Id.Length)]}.part";
        if (Settings.SkipExisting && !it.ForceRedownload && File.Exists(target) && !File.Exists(part))
        {
            // Already downloaded earlier: use that file instead of fetching it again.
            it.FilePath = target;
            it.AlreadyThere = target;
            it.TotalBytes = new FileInfo(target).Length;
            return;
        }
        long existing = File.Exists(part) ? new FileInfo(part).Length : 0;
        // Only resume when we have a validator (strong ETag or Last-Modified) from the earlier run,
        // so a file replaced on the server while paused can never be spliced into a corrupted download.
        if (existing > 0 && string.IsNullOrEmpty(it.ResumeValidator))
        {
            try { File.Delete(part); } catch { }
            existing = 0;
        }

        async Task<HttpResponseMessage> Send(long from, string validator)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, it.Url);
            if (from > 0 && validator.Length > 0)
            {
                req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, null);
                req.Headers.TryAddWithoutValidation("If-Range", validator);
            }
            return await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        var buf = new byte[1 << 16];
        long limit = ParseLimit(Settings.SpeedLimit);
        // Size reads to the speed budget when throttled so low limits (e.g. 10 KB/s) stay smooth and accurate.
        int chunk = limit > 0 ? (int)Math.Clamp(limit / 4, 1024, buf.Length) : buf.Length;
        var sw = Stopwatch.StartNew();
        long sessionBytes = 0, winBytes = 0;
        double lastT = 0;
        int slices = 0;

        while (true)
        {
            var first = await Send(existing, it.ResumeValidator);
            bool restart = existing > 0 && first.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable;
            bool validResume = false;
            if (!restart && existing > 0 && first.StatusCode == HttpStatusCode.PartialContent)
            {
                var cr = first.Content.Headers.ContentRange;
                validResume = cr is { HasRange: true, From: long rangeFrom } && rangeFrom == existing;
                if (validResume && it.ResumeValidator.StartsWith('"') && first.Headers.ETag is { } ret
                    && !string.Equals(ret.ToString(), it.ResumeValidator, StringComparison.Ordinal))
                    validResume = false;
                if (!validResume) restart = true;
            }
            if (restart)
            {
                first.Dispose();
                try { File.Delete(part); } catch { }
                existing = 0;
                it.ResumeValidator = "";
                first = await Send(0, "");
            }
            using var resp = first;
            resp.EnsureSuccessStatusCode();
            bool resumed = validResume && existing > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
            if (!resumed)
            {
                existing = 0;
                it.ResumeValidator = ExtractResumeValidator(resp);
            }
            else if (ExtractResumeValidator(resp) is { Length: > 0 } updated)
            {
                it.ResumeValidator = updated;
            }

            var contentRange = resp.Content.Headers.ContentRange;
            long? expectedSlice = resp.Content.Headers.ContentLength;
            if (expectedSlice == null && resumed && contentRange is { HasRange: true, From: long f, To: long to } && to >= f)
                expectedSlice = to - f + 1;
            long total = contentRange is { HasLength: true, Length: long rangeLen }
                ? rangeLen
                : expectedSlice is long len ? len + existing : 0;
            it.TotalBytes = total;

            long done = existing;
            long readThisSlice = 0;
            await using (var src = await resp.Content.ReadAsStreamAsync(ct))
            await using (var dst = new FileStream(part, resumed ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, true))
            {
                int n;
                while ((n = await src.ReadAsync(buf.AsMemory(0, chunk), ct)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                    done += n; readThisSlice += n; sessionBytes += n; winBytes += n;
                    var t = sw.Elapsed.TotalSeconds;
                    if (t - lastT >= 0.5)
                    {
                        it.Speed = winBytes / (t - lastT); winBytes = 0; lastT = t;
                        it.Eta = total > 0 && it.Speed > 0 ? (total - done) / it.Speed : -1;
                    }
                    it.DoneBytes = done;
                    it.Progress = total > 0 ? Math.Clamp((double)done / total, 0, 1) : 0;
                    if (limit > 0)
                    {
                        var wait = sessionBytes / (double)limit - sw.Elapsed.TotalSeconds;
                        if (wait > 0.005) await Task.Delay(TimeSpan.FromSeconds(wait), ct);
                    }
                }
            }

            // Preserve the partial file and fail rather than committing a truncated response as Done.
            if (expectedSlice is long need && readThisSlice < need)
                throw new IOException("The download ended early before finishing. Try again to resume.");
            if (total > 0 && done < total)
            {
                // Bounded 206 slice (e.g. bytes 500-749/1000): request the next range while we have progress and a validator.
                if (readThisSlice <= 0 || string.IsNullOrEmpty(it.ResumeValidator) || ++slices > 1000)
                    throw new IOException("The server only sent part of the file. Try again to resume.");
                existing = done;
                continue;
            }
            break;
        }
        if (!Settings.SkipExisting || it.ForceRedownload)
        {
            File.Move(part, target, true);
        }
        else
        {
            // A file that appeared under this name while downloading (another download finishing first) is kept:
            // this one takes the next free number.
            var b = Path.Combine(folder, Path.GetFileNameWithoutExtension(target));
            var ext = Path.GetExtension(target);
            for (int i = 2; ; i++)
            {
                try { File.Move(part, target); break; }
                catch (IOException) when (File.Exists(target) && i < 1000) { target = $"{b} ({i}){ext}"; }
            }
        }
        it.ResumeValidator = "";
        it.FilePath = target;
        it.TotalBytes = new FileInfo(target).Length;
    }

    static string ExtractResumeValidator(HttpResponseMessage resp)
    {
        if (resp.Headers.ETag is { IsWeak: false } etag) return etag.ToString();
        if (resp.Content.Headers.LastModified is { } lm && (resp.Headers.Date is not { } date || (date - lm).TotalSeconds >= 1))
            return lm.ToString("R");
        return "";
    }

    static long ParseLimit(string s)
    {
        s = (s ?? "").Trim().ToUpperInvariant();
        if (s.Length == 0) return 0;
        double mul = 1;
        if (s.EndsWith("K")) { mul = 1024; s = s[..^1]; }
        else if (s.EndsWith("M")) { mul = 1024 * 1024; s = s[..^1]; }
        else if (s.EndsWith("G")) { mul = 1024 * 1024 * 1024; s = s[..^1]; }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (long)(v * mul) : 0;
    }

    // ---------- engine install / update ----------

    const string YtDlpBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    const string FfmpegBase = "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/";
    const string MacFfmpegBase = "https://ffmpeg.martin-riedl.de/redirect/latest/macos/";
    const string DenoBase = "https://github.com/denoland/deno/releases/latest/download/";

    /// <summary>The ready-made yt-dlp program for this system.</summary>
    public static string EngineUrl =>
        Platform.IsWindows ? YtDlpBase + "yt-dlp.exe"
        : Platform.IsMac ? YtDlpBase + "yt-dlp_macos"
        : YtDlpBase + (Platform.IsArm ? "yt-dlp_linux_aarch64" : "yt-dlp_linux");

    static string DenoUrl =>
        Platform.IsWindows ? DenoBase + "deno-x86_64-pc-windows-msvc.zip"
        : Platform.IsMac ? DenoBase + (Platform.IsArm ? "deno-aarch64-apple-darwin.zip" : "deno-x86_64-apple-darwin.zip")
        : DenoBase + (Platform.IsArm ? "deno-aarch64-unknown-linux-gnu.zip" : "deno-x86_64-unknown-linux-gnu.zip");

    /// <summary>Rough size of the one-time download, for messages.</summary>
    public static string InstallSize => Platform.IsMac ? "about 140 MB" : Platform.IsLinux ? "about 240 MB" : "about 150 MB";

    /// <summary>Installs yt-dlp (and ffmpeg + Deno when <paramref name="withFfmpeg"/> is true).
    /// Returns null if everything succeeded, or the error message if only the optional Deno helper failed
    /// (leaving yt-dlp and ffmpeg ready for ordinary downloads).</summary>
    public static async Task<string?> InstallEngineAsync(IProgress<(string, double)> progress, bool withFfmpeg, CancellationToken ct, string? proxyOverride = null, string? ffmpegPathOverride = null)
    {
        using var customHttp = proxyOverride != null ? CreateHttp(proxyOverride) : null;
        var http = customHttp ?? Http;
        var target = Path.Combine(ToolsDir, Platform.Exe("yt-dlp"));
        await FetchAsync(EngineUrl, target + ".part", "Download engine", progress, ct, http);
        File.Move(target + ".part", target, true);
        Platform.MakeExecutable(target);
        ForgetTools();
        if (withFfmpeg && (ffmpegPathOverride != null ? ResolveFfmpeg(ffmpegPathOverride) == null : !HasFfmpeg))
        {
            const string label = "Video converter (ffmpeg)";
            if (Platform.IsWindows)
            {
                await InstallWindowsFfmpegAsync(progress, ct, http);
            }
            else if (Platform.IsMac)
            {
                var arch = Platform.IsArm ? "arm64" : "amd64";
                foreach (var tool in new[] { "ffmpeg", "ffprobe" })
                {
                    var zip = Path.Combine(ToolsDir, tool + ".zip");
                    await FetchAsync($"{MacFfmpegBase}{arch}/release/{tool}.zip", zip, tool == "ffmpeg" ? label : "Media reader (ffprobe)", progress, ct, http);
                    progress.Report(("Unpacking video converter…", 1));
                    await Task.Run(() => ExtractFromZip(zip, tool), ct);
                    File.Delete(zip);
                }
            }
            else
            {
                var archive = Path.Combine(ToolsDir, "ffmpeg.tar.xz");
                await FetchAsync(FfmpegBase + (Platform.IsArm ? "ffmpeg-master-latest-linuxarm64-gpl.tar.xz" : "ffmpeg-master-latest-linux64-gpl.tar.xz"), archive, label, progress, ct, http);
                progress.Report(("Unpacking video converter…", 1));
                await ExtractFromTarXzAsync(archive, ct, "ffmpeg", "ffprobe");
                File.Delete(archive);
            }
        }
        string? denoError = null;
        if (withFfmpeg) await EnsureJsRuntimesAsync(ct);
        if (withFfmpeg && !HasJsRuntime)
        {
            try { await InstallDenoCoreAsync(progress, ct, http); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { denoError = ex is OperationCanceledException ? "The download timed out." : ex.Message; }
        }
        ForgetTools();
        await EnsureJsRuntimesAsync(ct);
        progress.Report(("Ready", 1));
        return denoError;
    }

    /// <summary>Downloads and unpacks Deno into ClipHarbor's tools folder so yt-dlp can solve YouTube's JS challenges.</summary>
    public static async Task InstallDenoAsync(IProgress<(string, double)> progress, CancellationToken ct, string? proxyOverride = null)
    {
        using var customHttp = proxyOverride != null ? CreateHttp(proxyOverride) : null;
        await InstallDenoCoreAsync(progress, ct, customHttp ?? Http);
        ForgetTools();
        await EnsureJsRuntimesAsync(ct);
        progress.Report(("Ready", 1));
    }

    static async Task InstallDenoCoreAsync(IProgress<(string, double)> progress, CancellationToken ct, HttpClient http)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var exe = Platform.Exe("deno");
        var zip = Path.Combine(ToolsDir, $"deno-{id}.zip");
        var part = Path.Combine(ToolsDir, $"{exe}.part-{id}");
        var target = Path.Combine(ToolsDir, exe);
        try
        {
            await FetchAsync(DenoUrl, zip, "YouTube helper (Deno)", progress, ct, http);
            progress.Report(("Unpacking YouTube helper…", 1));
            await Task.Run(() =>
            {
                using var z = ZipFile.OpenRead(zip);
                var entry = z.Entries.FirstOrDefault(e => e.Name.Equals(exe, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("The downloaded Deno archive did not contain " + exe + ".");
                entry.ExtractToFile(part, true);
                Platform.MakeExecutable(part);
                File.Move(part, target, true);
            }, ct);
            // A fresh copy is the newest one: the monthly update check (UpdateDenoQuietlyAsync) starts from here.
            try { File.WriteAllText(DenoCheckedMarker, ""); } catch { }
        }
        finally
        {
            try { if (File.Exists(zip)) File.Delete(zip); } catch { }
            try { if (File.Exists(part)) File.Delete(part); } catch { }
        }
    }

    /// <summary>Windows uses the "shared" ffmpeg build: ffmpeg.exe and ffprobe.exe share one set of library
    /// files (DLLs) instead of each carrying its own copy, which halves the download and the space used.
    /// Everything is unpacked to a side folder first and swapped in with rollback, so a failure leaves the old copy working.</summary>
    static async Task InstallWindowsFfmpegAsync(IProgress<(string, double)> progress, CancellationToken ct, HttpClient? http = null)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var zip = Path.Combine(ToolsDir, $"ffmpeg-{id}.zip");
        var stage = Path.Combine(ToolsDir, $"ffmpeg-new-{id}");
        var backup = Path.Combine(ToolsDir, $"ffmpeg-old-{id}");
        bool swapped = false;
        try
        {
            // Clean up any leftover backups from an earlier update that happened while ffmpeg was still running.
            foreach (var stale in Directory.EnumerateDirectories(ToolsDir, "ffmpeg-old-*"))
                try { Directory.Delete(stale, true); } catch { }

            await FetchAsync(FfmpegBase + "ffmpeg-master-latest-win64-gpl-shared.zip", zip, "Video converter (ffmpeg)", progress, ct, http);
            progress.Report(("Unpacking video converter…", 1));
            await Task.Run(() =>
            {
                Directory.CreateDirectory(stage);
                using (var z = ZipFile.OpenRead(zip))
                    foreach (var e in z.Entries)
                    {
                        // Only the programs we use and the DLLs in bin/ (not ffplay, headers or link libraries).
                        var inBin = e.FullName.Replace('\\', '/').Contains("/bin/");
                        var n = e.Name.ToLowerInvariant();
                        if (inBin && (n is "ffmpeg.exe" or "ffprobe.exe" || n.EndsWith(".dll"))) e.ExtractToFile(Path.Combine(stage, n), true);
                    }
                if (!File.Exists(Path.Combine(stage, "ffmpeg.exe")) || !Directory.EnumerateFiles(stage, "avcodec-*.dll").Any())
                    throw new InvalidOperationException("The converter download didn't contain what was expected.");

                // Back up the existing converter and all its DLLs before moving the new files in.
                // If anything fails partway, roll back so the working installation stays intact.
                var existing = new List<string>();
                foreach (var exe in new[] { "ffmpeg.exe", "ffprobe.exe" })
                {
                    var p = Path.Combine(ToolsDir, exe);
                    if (File.Exists(p)) existing.Add(p);
                }
                existing.AddRange(Directory.EnumerateFiles(ToolsDir, "*.dll"));

                var backedUp = new List<string>();
                var installed = new List<string>();
                Directory.CreateDirectory(backup);
                try
                {
                    foreach (var old in existing)
                    {
                        var name = Path.GetFileName(old);
                        File.Move(old, Path.Combine(backup, name));
                        backedUp.Add(name);
                    }
                    foreach (var f in Directory.EnumerateFiles(stage))
                    {
                        var name = Path.GetFileName(f);
                        File.Move(f, Path.Combine(ToolsDir, name));
                        installed.Add(name);
                    }
                    swapped = true;
                }
                catch
                {
                    foreach (var name in installed)
                        try { File.Delete(Path.Combine(ToolsDir, name)); } catch { }
                    foreach (var name in backedUp)
                        try { File.Move(Path.Combine(backup, name), Path.Combine(ToolsDir, name), true); } catch { }
                    throw;
                }
            }, ct);
        }
        finally
        {
            try { File.Delete(zip); } catch { }
            try { if (Directory.Exists(stage)) Directory.Delete(stage, true); } catch { }
            try
            {
                if (Directory.Exists(backup) && (swapped || !Directory.EnumerateFileSystemEntries(backup).Any()))
                    Directory.Delete(backup, true);
            }
            catch { }
        }
        ForgetTools();
    }

    /// <summary>True when ClipHarbor's own Windows converter is the older, twice-as-large "static" build.</summary>
    public static bool HasOldStaticFfmpeg =>
        Platform.IsWindows && File.Exists(Path.Combine(ToolsDir, "ffmpeg.exe")) && !Directory.EnumerateFiles(ToolsDir, "avcodec-*.dll").Any();

    /// <summary>Swaps an older static converter for the shared build. Quiet; returns whether it was done.</summary>
    public static async Task<bool> MoveToSharedFfmpegAsync(CancellationToken ct)
    {
        if (!HasOldStaticFfmpeg) return false;
        try { await InstallWindowsFfmpegAsync(new Progress<(string, double)>(_ => { }), ct); return true; }
        catch { return false; }
    }

    static void ExtractFromZip(string zip, params string[] names)
    {
        using var z = ZipFile.OpenRead(zip);
        foreach (var e in z.Entries)
        {
            if (!names.Contains(e.Name, StringComparer.OrdinalIgnoreCase)) continue;
            var dest = Path.Combine(ToolsDir, e.Name.ToLowerInvariant());
            e.ExtractToFile(dest, true);
            Platform.MakeExecutable(dest);
        }
    }

    /// <summary>.NET can't read .xz, so Linux uses the system's tar (installed almost everywhere).</summary>
    static async Task ExtractFromTarXzAsync(string archive, CancellationToken ct, params string[] names)
    {
        var tmp = Path.Combine(ToolsDir, "unpack");
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        Directory.CreateDirectory(tmp);
        try
        {
            var psi = new ProcessStartInfo("tar") { UseShellExecute = false, RedirectStandardError = true };
            foreach (var a in new[] { "-xJf", archive, "-C", tmp }) psi.ArgumentList.Add(a);
            Process p;
            try { p = Process.Start(psi)!; }
            catch { throw new InvalidOperationException("Couldn't unpack the converter. Install ffmpeg with your package manager instead (for example: sudo apt install ffmpeg)."); }
            using (p)
            {
                var err = await p.StandardError.ReadToEndAsync(ct);
                await p.WaitForExitAsync(ct);
                if (p.ExitCode != 0)
                    throw new InvalidOperationException("Couldn't unpack the converter (" + CleanError(err) + "). Install ffmpeg with your package manager instead (for example: sudo apt install ffmpeg).");
            }
            foreach (var f in Directory.EnumerateFiles(tmp, "*", SearchOption.AllDirectories))
            {
                var n = Path.GetFileName(f);
                if (!names.Contains(n)) continue;
                var dest = Path.Combine(ToolsDir, n);
                File.Move(f, dest, true);
                Platform.MakeExecutable(dest);
            }
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    static readonly TimeSpan FetchReadTimeout = TimeSpan.FromSeconds(45);

    static async Task FetchAsync(string url, string dest, string label, IProgress<(string, double)> progress, CancellationToken ct, HttpClient? http = null)
    {
        var client = http ?? Http;
        var readTimeout = client.Timeout > TimeSpan.Zero && client.Timeout < FetchReadTimeout
            ? client.Timeout
            : FetchReadTimeout;
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            readCts.CancelAfter(readTimeout);
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, readCts.Token);
            readCts.CancelAfter(Timeout.InfiniteTimeSpan);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0;
            readCts.CancelAfter(readTimeout);
            await using var src = await resp.Content.ReadAsStreamAsync(readCts.Token);
            readCts.CancelAfter(Timeout.InfiniteTimeSpan);
            await using var dst = File.Create(dest);
            var buf = new byte[1 << 16]; long done = 0; int n;
            while (true)
            {
                readCts.CancelAfter(readTimeout);
                n = await src.ReadAsync(buf, readCts.Token);
                readCts.CancelAfter(Timeout.InfiniteTimeSpan);
                if (n <= 0) break;
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                progress.Report(($"{label}: {Fmt.Bytes(done)}{(total > 0 ? " of " + Fmt.Bytes(total) : "")}", total > 0 ? (double)done / total : 0));
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && (ex is OperationCanceledException || readCts.IsCancellationRequested))
        {
            throw new TimeoutException("The download timed out.", ex);
        }
    }

    public static async Task<string> UpdateEngineAsync(CancellationToken ct, string? proxyOverride = null, string? enginePathOverride = null)
    {
        var (code, o, e) = await RunAsync(UpdateArgs(proxyOverride), ct, enginePathOverride);
        if (code == 0) _jsRuntimesUnsupported = _pluginDirsUnsupported = false;
        var text = (o + "\n" + e).Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
        return code == 0 ? (text.Length > 0 ? text : "Engine is up to date.") : CleanError(e);
    }

    /// <summary>True when yt-dlp is the copy ClipHarbor installed (not one from Homebrew, pip or a package manager).</summary>
    public static bool IsOwnEngine =>
        YtDlp is { } y && Path.GetFullPath(Path.GetDirectoryName(y) ?? "").TrimEnd(Path.DirectorySeparatorChar)
            .Equals(Path.GetFullPath(ToolsDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);

    /// <summary>Flatpak and snap: yt-dlp comes with the app, which can't be changed. A copy in ClipHarbor's tools folder can
    /// update itself daily like on other systems, since sites change faster than ClipHarbor releases.</summary>
    public static void UseUpdatableFlatpakEngine()
    {
        if (Platform.BundledEngine is not { } bundled) return;
        var own = Path.Combine(ToolsDir, "yt-dlp");
        if (File.Exists(own) || !File.Exists(bundled)) return;
        try
        {
            File.Copy(bundled, own + ".part", true);
            Platform.MakeExecutable(own + ".part");
            File.Move(own + ".part", own, true);
            ForgetTools();
        }
        catch { }
    }

    /// <summary>Quietly updates ClipHarbor's own yt-dlp. Returns the new version, or null when nothing changed.</summary>
    public static async Task<string?> UpdateEngineQuietlyAsync(CancellationToken ct)
    {
        if (!IsOwnEngine) return null;
        try
        {
            var (code, o, e) = await RunAsync(UpdateArgs(), ct);
            if (code != 0) return null;
            _jsRuntimesUnsupported = _pluginDirsUnsupported = false;
            var m = System.Text.RegularExpressions.Regex.Match(o + "\n" + e, @"Updated yt-dlp to (\S+)");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch { return null; }
    }

    /// <summary>ClipHarbor's own Deno (the one "Add YouTube helper" installed), not one the person installed themselves.</summary>
    static string OwnDenoPath => Path.Combine(ToolsDir, Platform.Exe("deno"));

    public static bool HasOwnDeno => Runner == null && !Platform.IsFlatpak && File.Exists(OwnDenoPath);

    static int _denoUpdating;

    static string DenoCheckedMarker => Path.Combine(ToolsDir, "deno.checked");

    /// <summary>About once a month, swaps ClipHarbor's own Deno for the newest release when there is one (the same
    /// one a fresh install gets). yt-dlp asks for newer Deno versions from time to time; an old copy would then
    /// quietly stop Premium audio and signed-in YouTube. Returns the new version, or null when nothing changed.</summary>
    public static async Task<string?> UpdateDenoQuietlyAsync(CancellationToken ct)
    {
        if (!HasOwnDeno || Interlocked.Exchange(ref _denoUpdating, 1) == 1) return null;
        try
        {
            var marker = DenoCheckedMarker;
            if (File.Exists(marker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < TimeSpan.FromDays(30)) return null;

            Version? current = null;
            using (var quick = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                quick.CancelAfter(TimeSpan.FromSeconds(15));
                var (code, o, e) = await RunProcessOnceAsync(OwnDenoPath, new[] { "--version" }, quick.Token);
                var m = Regex.Match(o + "\n" + e, @"\bdeno\s+(\d+\.\d+\.\d+)", RegexOptions.IgnoreCase);
                if (code == 0 && m.Success) Version.TryParse(m.Groups[1].Value, out current);
            }

            // The "latest" page sends you on to the newest release's tag (…/releases/tag/v2.5.6).
            Version? latest;
            using (var quick = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                quick.CancelAfter(TimeSpan.FromSeconds(30));
                using var req = new HttpRequestMessage(HttpMethod.Head, "https://github.com/denoland/deno/releases/latest");
                using var res = await Http.SendAsync(req, quick.Token);
                var tag = res.RequestMessage?.RequestUri?.Segments.LastOrDefault()?.Trim('/').TrimStart('v');
                if (!res.IsSuccessStatusCode || !Version.TryParse(tag, out latest)) return null;
            }

            string? updated = null;
            if (current == null || latest > current)
            {
                await InstallDenoCoreAsync(new Progress<(string, double)>(_ => { }), ct, Http);
                ForgetTools();
                updated = latest.ToString();
            }
            // Only after a check that went through, so a failed one is tried again the next day.
            File.WriteAllText(marker, latest.ToString());
            return updated;
        }
        catch { return null; }
        finally { Interlocked.Exchange(ref _denoUpdating, 0); }
    }

    public static async Task<string> EngineVersionAsync(string? enginePathOverride = null)
    {
        if (Runner == null && ResolveYtDlp(enginePathOverride) == null) return "";
        try { var (_, o, _) = await RunAsync(new[] { "--version" }, CancellationToken.None, enginePathOverride); return o.Trim(); }
        catch { return ""; }
    }
}

/// <summary>The site wants the person to be signed in; signing in through a browser in Settings may fix it.</summary>
/// <summary>Runs yt-dlp somewhere it can't be started as a normal program (youtubedl-android on phones).</summary>
public interface IYtDlpRunner
{
    /// <summary>Runs yt-dlp with these options (the link last), calling <paramref name="onLine"/> for each line it prints.</summary>
    Task<(int code, string stdout, string stderr)> RunAsync(IReadOnlyList<string> args, Action<string>? onLine, CancellationToken ct);
    /// <summary>The ffmpeg program ClipHarbor can run itself (GIFs, making videos smaller), or null.</summary>
    string? FfmpegPath { get; }
    /// <summary>Settings ffmpeg needs to start, such as where its libraries are.</summary>
    IReadOnlyDictionary<string, string> FfmpegEnvironment { get; }
    /// <summary>Done once the first-run unpacking (Python, ffmpeg's libraries) has finished.</summary>
    Task Ready { get; }
}

public class SignInNeededException(string message, SignInProblem problem) : InvalidOperationException(message)
{
    public SignInProblem Problem { get; } = problem;
}

public enum SignInProblem { None, SiteWantsSignIn, BrowserUnreadable }
