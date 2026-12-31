using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipHarbor;

public enum MediaKind { Video, Audio, Animation }

public enum ItemStatus { Queued, Downloading, Paused, Done, Failed, Canceled }

/// <summary>What to download and how. Used per item, for Smart Mode and for subscriptions.</summary>
public class DownloadOptions
{
    public MediaKind Kind { get; set; } = MediaKind.Video;
    /// <summary>Container: mp4/mkv/webm for video, mp3/m4a/opus/wav/flac for audio.</summary>
    public string Format { get; set; } = "mp4";
    /// <summary>Max video height, 0 = best available.</summary>
    public int MaxHeight { get; set; } = 1080;
    public bool Subtitles { get; set; }
    public bool EmbedSubtitles { get; set; } = true;
    public List<string> SubtitleLanguages { get; set; } = new() { "en" };
    /// <summary>Only take subtitles someone made for the video, not the site's automatic ones.</summary>
    public bool SkipAutoSubtitles { get; set; }
    /// <summary>The languages were ticked in one video's own list, so they're its exact track names. Typed ones
    /// ("en") also stand for regional tracks ("en-GB") when automatic subtitles are skipped.</summary>
    public bool ExactSubtitleLanguages { get; set; }
    public string Folder { get; set; } = "";
    public bool PlaylistSubfolder { get; set; } = true;
    /// <summary>GIF/WebP: largest width in pixels, 0 = keep the video's size.</summary>
    public int AnimationWidth { get; set; } = 480;
    /// <summary>GIF/WebP: also keep the downloaded video file.</summary>
    public bool KeepVideo { get; set; }
    /// <summary>Video: shrink the finished file to fit this many MB (e.g. 20 for Discord), 0 = no limit.</summary>
    public int TargetSizeMB { get; set; }

    public DownloadOptions Clone()
    {
        var c = (DownloadOptions)MemberwiseClone();
        c.SubtitleLanguages = new List<string>(SubtitleLanguages);
        return c;
    }

    public string Describe()
    {
        if (Kind == MediaKind.Audio) return $"{Format.ToUpperInvariant()} audio";
        if (Kind == MediaKind.Animation) return $"{Format.ToUpperInvariant()} · {(AnimationWidth > 0 ? AnimationWidth + " px" : "full size")}";
        if (TargetSizeMB > 0) return $"{Format.ToUpperInvariant()} · under {SizeText(TargetSizeMB)}";
        var q = MaxHeight <= 0 ? "Best" : QualityLabel(MaxHeight);
        return $"{Format.ToUpperInvariant()} · {q}";
    }

    /// <summary>The size limits offered: label and MB.</summary>
    public static readonly (string label, int mb)[] SizeLimits =
        { ("No limit", 0),("20 MB · Discord", 20),("50 MB · Nitro Basic", 50), ("100 MB", 100), ("500 MB", 500), ("1 GB · Discord Nitro", 1000) };

    /// <summary>A size limit as shown in texts and file names: "20 MB", "1 GB".</summary>
    public static string SizeText(int mb) => mb >= 1000 && mb % 1000 == 0 ? $"{mb / 1000} GB" : $"{mb} MB";

    internal static readonly int[] StandardHeights = { 144, 240, 360, 480, 720, 1080, 1440, 2160, 4320 };

    /// <summary>Wider than 16:9 (a film without black bars, an ultrawide game) or taller than 9:16.</summary>
    static bool IsLong(int width, int height) => width > 0 && height > 0 && Math.Round(width / (double)height, 2) is > 1.8 or < 0.55;

    /// <summary>The long side of a 16:9 picture of a quality: 1920 for 1080p.</summary>
    static double LongSide(int quality) => quality * 16 / 9.0;

    /// <summary>The smaller side, which is what "p" counts (720x1280 is 720p). Some sites only tell the height.</summary>
    static int Side(int width, int height) => width > 0 ? Math.Min(width, height) : height;

    /// <summary>The "p" people know a picture size by. That's the smaller side (720x1280 is 720p), except for a very
    /// wide or tall picture, which goes by its long side: a film of 1920x804 is 1080p. YouTube fits every video into
    /// the 16:9 sizes, so there 2560x1080 is 1440p; elsewhere (Twitch, X) that's 1080p.</summary>
    public static int NamedHeight(int width, int height, bool youTube = false)
    {
        // Sizes a few pixels off (1920x1088, 640x358) count as the standard one.
        static bool Near(double a, double b) => Math.Abs(a - b) <= b * 0.02;
        int side = Side(width, height), length = Math.Max(width, height);
        if (IsLong(width, height) && (youTube || !StandardHeights.Contains(side)))
        {
            if (StandardHeights.FirstOrDefault(q => Near(length, LongSide(q))) is > 0 and var film) return film;
            if (youTube && StandardHeights.FirstOrDefault(q => side <= q * 1.02 && length <= LongSide(q) * 1.02) is > 0 and var box) return box;
        }
        return StandardHeights.FirstOrDefault(q => Near(side, q)) is > 0 and var exact ? exact : side;
    }

    /// <summary>yt-dlp filters for "at most this quality", the ones to try first at the front. <see cref="PickSize"/>
    /// follows the same steps, so the quality menu offers what is really downloaded.</summary>
    public static List<string> QualityFilters(int quality, bool youTube)
    {
        if (quality <= 0) return new() { "" };
        var list = new List<string>();
        // Exactly that quality by its smaller side. Not on YouTube, where 2560x1080 is the 1440p version.
        if (!youTube) list.AddRange(new[] { $"[aspect_ratio<1][width={quality}]", $"[aspect_ratio>=?1][height={quality}]" });
        // A very wide or tall one goes by its long side: "at most 1080 high" would take a film's 1440p version (2560x1072).
        int from = (int)Math.Ceiling(LongSide(quality) * 0.98), to = (int)(LongSide(quality) * 1.02);
        list.AddRange(new[] { $"[aspect_ratio>1.8][width>={from}][width<={to}]", $"[aspect_ratio<0.55][height>={from}][height<={to}]" });
        // Otherwise the smaller side is the limit: the width of a vertical video, the height of a wide one. Limiting a
        // vertical one by height would make "720p" a 404x720 video. Formats without a known shape count as wide.
        list.AddRange(new[] { $"[aspect_ratio<1][width<={quality}]", $"[aspect_ratio>=?1][height<={quality}]" });
        return list;
    }

    /// <summary>Which of a video's picture sizes choosing a quality downloads (see <see cref="QualityFilters"/>).</summary>
    public static (int width, int height)? PickSize(IEnumerable<(int width, int height)> sizes, int quality, bool youTube)
    {
        var best = sizes.OrderByDescending(s => Side(s.width, s.height)).ThenByDescending(s => s.width).ToList();
        int from = (int)Math.Ceiling(LongSide(quality) * 0.98), to = (int)(LongSide(quality) * 1.02);
        foreach (var fits in new Func<(int width, int height), bool>[]
        {
            s => !youTube && Side(s.width, s.height) == quality,
            s => IsLong(s.width, s.height) && Math.Max(s.width, s.height) >= from && Math.Max(s.width, s.height) <= to,
            s => Side(s.width, s.height) <= quality,
        })
            if (best.FindIndex(s => fits(s)) is >= 0 and var i) return best[i];
        return null;
    }

    public static string QualityLabel(int h) => h switch
    {
        >= 4320 => "8K",
        >= 2160 => "4K",
        >= 1440 => "1440p",
        _ => h + "p"
    };
}

public class DownloadItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public string Uploader { get; set; } = "";
    public string ThumbnailUrl { get; set; } = "";
    public double DurationSeconds { get; set; }
    public string Playlist { get; set; } = "";
    public DownloadOptions Options { get; set; } = new();
    public ItemStatus Status { get; set; } = ItemStatus.Queued;
    public string Message { get; set; } = "";
    public string FilePath { get; set; } = "";
    public long TotalBytes { get; set; }
    /// <summary>The finished video's picture size, read from the file (0 = not known: older entries, audio).</summary>
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }
    public long DoneBytes { get; set; }
    public bool Direct { get; set; }
    /// <summary>HTTP validator (strong ETag or Last-Modified) for safely resuming direct downloads via If-Range.</summary>
    public string ResumeValidator { get; set; } = "";
    /// <summary>Explicit re-download requested ("Download again" / format change): fetch a fresh copy even when
    /// "Skip existing" is on, keeping any existing file intact until the new transfer succeeds.</summary>
    public bool ForceRedownload { get; set; }
    /// <summary>Original file path that an explicit re-download may replace in place (retained across retries
    /// so a failed commit never drifts into staging or overwrites a different download's file).</summary>
    public string RedownloadTarget { get; set; } = "";
    /// <summary>Staged video stem when the main video already committed to <see cref="RedownloadTarget"/> but
    /// a sidecar file (e.g. subtitle) failed to move, so retrying finishes moving the remaining staged files.</summary>
    public string PendingStageStem { get; set; } = "";
    /// <summary>Whether remaining staged sidecar files may overwrite existing targets on retry.</summary>
    public bool PendingStageOverwrite { get; set; }
    /// <summary>Relative paths inside the staging folder of sidecar files (subtitles / kept video) still waiting
    /// to move after the main video committed, so retry verifies every file before marking complete.</summary>
    public List<string> PendingStageFiles { get; set; } = new();
    /// <summary>Fingerprint of the options that produced the staged files, so changing format/subtitles starts fresh staging.</summary>
    public string PendingStageSignature { get; set; } = "";
    /// <summary>Sidecar subtitle files created by ClipHarbor for this row, so re-downloading replaces only
    /// subtitles this row owns and preserves any hand-written/untracked subtitles on disk.</summary>
    public List<string> SubtitleFiles { get; set; } = new();
    /// <summary>Whether subtitles were actually saved (sidecar or embedded) when this download finished.
    /// Null while not yet finished (or for legacy saved items).</summary>
    public bool? HasSubtitles { get; set; }
    [JsonIgnore] internal bool SavedSidecarSubtitles { get; set; }
    [JsonIgnore] internal bool EmbeddedSubtitlesReported { get; set; }
    /// <summary>Set when converting a file already on this computer (no download).</summary>
    public string SourceFile { get; set; } = "";
    /// <summary>The site only allowed this download with the browser sign-in.</summary>
    public bool UseSignIn { get; set; }
    /// <summary>Set when YouTube Premium audio fell back to public audio for this download.</summary>
    public AudioFallbackKind AudioFallback { get; set; }
    /// <summary>Transient hint from analysis: signed-in Premium formats already fell back to public formats,
    /// so the immediate download skips redundant failing signed-in attempts (cleared on consume).</summary>
    [JsonIgnore] public bool SkipPremiumAudio { get; set; }
    /// <summary>A file name chosen for this download (without its ending); empty uses the usual name.</summary>
    public string FileName { get; set; } = "";
    /// <summary>Only this part of the video, in seconds; -1 = the whole video.</summary>
    public double ClipStart { get; set; } = -1;
    public double ClipEnd { get; set; } = -1;
    [JsonIgnore] public bool IsClip => ClipStart >= 0 && ClipEnd > ClipStart;
    public DateTime Added { get; set; } = DateTime.Now;

    /// <summary>What the list says about the format: what was asked for, and once a video is finished, the quality
    /// it really has ("MP4 · 720p" instead of "MP4 · Best").</summary>
    public string Describe() =>
        Status == ItemStatus.Done && Options.Kind == MediaKind.Video && VideoWidth > 0 && VideoHeight > 0
            ? $"{Options.Format.ToUpperInvariant()} · {DownloadOptions.QualityLabel(DownloadOptions.NamedHeight(VideoWidth, VideoHeight, Engine.IsYouTubeUrl(Url)))}"
            : Options.Describe();

    [JsonIgnore] public double Progress { get; set; }
    [JsonIgnore] public double Speed { get; set; }
    [JsonIgnore] public double Eta { get; set; } = -1;
    [JsonIgnore] public string Phase { get; set; } = "";
    /// <summary>The file the engine skipped as "already downloaded" during the current run, if any.</summary>
    [JsonIgnore] public string AlreadyThere { get; set; } = "";
}

public class Subscription
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public DownloadOptions Options { get; set; } = new();
    public HashSet<string> Seen { get; set; } = new();
    public DateTime LastChecked { get; set; }
    public string LastResult { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>A playlist whose whole list is in <see cref="Seen"/> (older versions only kept its first 50).</summary>
    public bool WholeListSeen { get; set; }
    /// <summary>A playlist whose uncapped list is in <see cref="Seen"/> (older versions capped at 2,000).</summary>
    public bool UncappedListSeen { get; set; }
}

public class AppSettings
{
    public string Theme { get; set; } = "System";
    /// <summary>Set once Light (the old default) was moved to System, so a Light chosen afterwards stays.</summary>
    public bool ThemeMovedToSystem { get; set; }
    /// <summary>Language code (Lang.Choices); "" follows the computer.</summary>
    public string Language { get; set; } = "";
    public int MaxConcurrent { get; set; } = 3;
    public string SpeedLimit { get; set; } = "";
    /// <summary>Pieces downloaded at once for each download, on sites that send video in pieces (yt-dlp -N).</summary>
    public int Connections { get; set; } = 4;
    public string Proxy { get; set; } = "";
    public string FileNameTemplate { get; set; } = "%(title)s.%(ext)s";
    public string CookiesBrowser { get; set; } = "";
    public bool UseYouTubePremiumAudio { get; set; }
    public bool EmbedThumbnail { get; set; } = true;
    public bool EmbedMetadata { get; set; } = true;
    public bool SkipExisting { get; set; } = true;
    public int SubscriptionCheckHours { get; set; } = 6;
    public string EnginePath { get; set; } = "";
    public string FfmpegPath { get; set; } = "";
    public bool SmartMode { get; set; }
    public DownloadOptions SmartOptions { get; set; } = new();
    public DownloadOptions LastOptions { get; set; } = new();
    public bool NotifyWhenDone { get; set; } = true;
    /// <summary>Closing the window keeps ClipHarbor in the tray while there are subscriptions or downloads.</summary>
    public bool RunInBackground { get; set; } = true;
    /// <summary>Start hidden in the tray when the person signs in to their computer.</summary>
    public bool StartAtLogin { get; set; }
    /// <summary>The "keep running in the background?" question was answered once.</summary>
    public bool BackgroundAsked { get; set; }
    /// <summary>Look for a newer ClipHarbor on GitHub at start and once a day.</summary>
    public bool CheckAppUpdates { get; set; } = true;
    /// <summary>Download and put new versions in place by itself; they start at the next restart.</summary>
    public bool InstallAppUpdates { get; set; } = true;
    /// <summary>Update ClipHarbor's own copy of yt-dlp at start and once a day; sites change often.</summary>
    public bool UpdateEngineAutomatically { get; set; } = true;
    /// <summary>SponsorBlock on YouTube: "" off, "mark" as chapters, "remove" cut out.</summary>
    public string SponsorBlock { get; set; } = "";
    /// <summary>Use GPU hardware encoding (NVENC / Quick Sync / AMF / VideoToolbox) when shrinking videos to a size limit.</summary>
    public bool HardwareEncoding { get; set; } = true;
}

public class AppState
{
    public AppSettings Settings { get; set; } = new();
    public List<DownloadItem> Items { get; set; } = new();
    public List<Subscription> Subscriptions { get; set; } = new();

    public static string DataDir => Platform.DataDir;

    static string FilePath => Path.Combine(DataDir, "state.json");

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string DefaultFolder() => Path.Combine(Platform.VideosDir(), "ClipHarbor");

    /// <param name="resumeInterrupted">Queue downloads that were running when the app last closed, instead of pausing them.</param>
    public static AppState Load(bool resumeInterrupted = false)
    {
        AppState s;
        try
        {
            s = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppState>(File.ReadAllText(FilePath), Json) ?? new AppState()
                : new AppState();
        }
        catch
        {
            // Keep a copy of a damaged file instead of overwriting it on the next save.
            try { File.Copy(FilePath, Path.Combine(DataDir, $"state.damaged-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true); } catch { }
            s = new AppState();
        }

        foreach (var o in new[] { s.Settings.SmartOptions, s.Settings.LastOptions })
            if (string.IsNullOrWhiteSpace(o.Folder)) o.Folder = DefaultFolder();
        foreach (var it in s.Items)
            if (it.Status == ItemStatus.Downloading) it.Status = resumeInterrupted ? ItemStatus.Queued : ItemStatus.Paused;
        // Pictures taken from videos (Engine.AddFrameThumbnailAsync). The data folder can move: a snap's is
        // copied to a new folder with every update. So they're found by file name in today's thumbs folder, and
        // the ones whose downloads are no longer in the list are removed.
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in s.Items)
            if (Path.IsPathRooted(it.ThumbnailUrl) && Path.GetFileName(Path.GetDirectoryName(it.ThumbnailUrl)) == "thumbs")
            {
                var name = Path.GetFileName(it.ThumbnailUrl);
                it.ThumbnailUrl = Path.Combine(Engine.ThumbsDir, name);
                keep.Add(name);
            }
        _ = Task.Run(() =>
        {
            try { foreach (var f in Directory.EnumerateFiles(Engine.ThumbsDir, "*.jpg")) if (!keep.Contains(Path.GetFileName(f))) File.Delete(f); }
            catch { }
        });
        return s;
    }

    static readonly object WriteLock = new();
    static long _nextSeq;
    static long _writtenSeq;

    /// <summary>A serialized copy of the state paired with a monotonic sequence number so older background
    /// writes can never overwrite newer ones.</summary>
    public readonly record struct StateSnapshot(long Seq, string Text);

    /// <summary>The state as text. Call on the UI thread, where the lists are changed, so it's never caught mid-change.</summary>
    public StateSnapshot Snapshot()
    {
        var text = JsonSerializer.Serialize(this, Json);
        return new StateSnapshot(Interlocked.Increment(ref _nextSeq), text);
    }

    /// <summary>Writes a snapshot to disk safely (whole file or nothing), skipping snapshots older than the
    /// last one already written. Fine to call from a background thread.</summary>
    public static void Write(StateSnapshot snap)
    {
        try
        {
            lock (WriteLock)
            {
                if (snap.Seq <= _writtenSeq) return;
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, snap.Text);
                File.Move(tmp, FilePath, true);
                _writtenSeq = snap.Seq;
            }
        }
        catch { /* never crash on save */ }
    }

    public void Save()
    {
        try { Write(Snapshot()); } catch { }
    }

    static StringComparison PathCase => Platform.IsLinux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>Whether a queued item has to wait before it starts: its last run is still stopping (after a quick
    /// pause and resume), or the same link, or another link with the same title, is downloading into the same
    /// folder right now (both would write the same files, partial ones included, at once).</summary>
    public bool MustWait<T>(DownloadItem it, IReadOnlyDictionary<string, T> running) =>
        running.ContainsKey(it.Id) || Items.Any(o => o != it && o.Status == ItemStatus.Downloading
            && string.Equals(SaveFolder(o), SaveFolder(it), PathCase)
            && (o.Url == it.Url || string.Equals(o.Title, it.Title, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The folder a download's file goes in, written one way: the default folder when none is set, the
    /// playlist's own folder when it gets one, no trailing slash.</summary>
    static string SaveFolder(DownloadItem it)
    {
        var f = string.IsNullOrWhiteSpace(it.Options.Folder) ? DefaultFolder() : it.Options.Folder;
        if (it.Options.PlaylistSubfolder && !string.IsNullOrWhiteSpace(it.Playlist)) f = Path.Combine(f, Engine.SafeName(it.Playlist));
        try { f = Path.GetFullPath(f); } catch { }
        return f.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>Whether another finished download (with a different URL) already owns <paramref name="path"/>.</summary>
    public bool IsOwnedByOther(DownloadItem it, string path) =>
        Settings.SkipExisting && it.SourceFile.Length == 0 && !string.IsNullOrEmpty(path)
        && Items.Any(o => o != it && o.Status == ItemStatus.Done && o.Url != it.Url && string.Equals(o.FilePath, path, PathCase));

    /// <summary>A finished download ended up with a file that belongs to a different link in the list: two
    /// videos with the same title, so the engine skipped this one as "already downloaded". Gives it a free
    /// name ("Title (2)") and queues it again. Returns whether it did.</summary>
    public bool TakeFreeNameIfShared(DownloadItem it)
    {
        // (With "skip files that already exist" off, the engine replaces files instead; nothing to fix up then.)
        if (!IsOwnedByOther(it, it.FilePath)) return false;
        var dir = Path.GetDirectoryName(it.FilePath) ?? "";
        var name = it.FileName.Length > 0 ? it.FileName : Path.GetFileNameWithoutExtension(it.FilePath);
        it.FileName = Engine.FreeName(dir, name);
        it.FilePath = "";
        it.ResumeValidator = "";
        it.Progress = 0; it.DoneBytes = 0; it.TotalBytes = 0;
        it.Status = ItemStatus.Queued;
        return true;
    }
}

public static class Fmt
{
    public static string Bytes(double b)
    {
        if (b <= 0) return "";
        string[] u = { "B", "KB", "MB", "GB", "TB" };
        int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return i == 0 ? $"{b:0} {u[i]}" : $"{b:0.#} {u[i]}";
    }

    /// <summary>A short date and time the way this computer shows them, e.g. "Nov 15, 7:24 AM" or "15 Nov, 07:24".
    /// An old one from another year shows that year instead of the time ("Nov 15, 2025"). One from the last six months
    /// can only mean one year, so December's downloads don't all change on January 1.</summary>
    public static string When(DateTime d) => When(d, DateTime.Now);

    public static string When(DateTime d, DateTime now)
    {
        var f = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat;
        // Month and day in the local order, with a short month name ("MMMM d" -> "MMM d").
        var day = f.MonthDayPattern.Replace("MMMM", "MMM");
        bool showYear = d.Year != now.Year && Math.Abs((now - d).TotalDays) > 183;
        return $"{d.ToString(day)}, {d.ToString(showYear ? "yyyy" : Platform.TimePattern)}";
    }

    public static string Duration(double s)
    {
        if (!double.IsFinite(s) || s <= 0) return "";
        var t = TimeSpan.FromSeconds(Math.Round(s));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    /// <summary>A point in a video: like Duration, but 0 shows as 0:00.</summary>
    public static string Time(double s) => !double.IsFinite(s) || s < 0.5 ? "0:00" : Duration(s);

    /// <summary>A short clip length, e.g. "45s", "1m 30s", "1h 02m 03s".</summary>
    public static string ClipLength(double s)
    {
        if (!double.IsFinite(s) || s <= 0) return "";
        var t = TimeSpan.FromSeconds(Math.Round(s));
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:00}m {t.Seconds:00}s";
        if (t.TotalMinutes >= 1) return t.Seconds == 0 ? $"{t.Minutes}m" : $"{t.Minutes}m {t.Seconds:00}s";
        return $"{Math.Max(1, (int)Math.Round(s))}s";
    }
}
