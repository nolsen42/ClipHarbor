using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace ClipHarbor;

public class SettingsDialog : Dialog
{
    public const int TabGeneral = 0;
    public const int TabDownloading = 1;
    public const int TabSubscriptions = 2;
    public const int TabEngineAbout = 3;

    readonly AppSettings _s;
    readonly string _initialLang;
    readonly ComboBox _theme = new() { Width = 160, ItemsSource = new[] { "System", "Light", "Dark" } };
    readonly ComboBox _language = new() { Width = 200, ItemsSource = Lang.Choices.Select(c => c.name).ToArray() };
    readonly NumericUpDown _parallel = new() { Minimum = 1, Maximum = 32, Width = 120, FormatString = "0", Increment = 1 };
    readonly TextBox _template = new() { Width = 300 };
    readonly CheckBox _skip = new() { Content = "Skip files that are already downloaded" };
    readonly CheckBox _notify = new() { Content = "Show a notice when downloads finish" };
    readonly NumericUpDown _connections = new() { Minimum = 1, Maximum = 16, Width = 120, FormatString = "0", Increment = 1 };
    readonly NumericUpDown _limit = new() { Minimum = 0, Maximum = 100000, Width = 140, FormatString = "0.#", Increment = 1 };
    readonly ComboBox _limitUnit = new() { Width = 90, ItemsSource = new[] { "MB/s", "KB/s" }, SelectedIndex = 0 };
    readonly TextBox _proxy = new() { Width = 300, Watermark = "e.g. http://127.0.0.1:8080" };
    readonly ComboBox _cookies = new() { Width = 160 };
    readonly CheckBox _premiumAudio = new() { Content = "Use browser sign-in for YouTube Premium audio" };
    readonly StackPanel _denoHintRow = new() { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    TabControl _tabs = null!;
    readonly CheckBox _thumb = new() { Content = "Use the video's thumbnail as the file's cover picture" };
    readonly CheckBox _meta = new() { Content = "Save the title, channel and upload date inside the file" };
    readonly CheckBox _hwEncode = new() { Content = "Use GPU to shrink videos faster" };
    readonly NumericUpDown _subHours = new() { Minimum = 0, Maximum = 168, Width = 120, FormatString = "0", Increment = 1 };
    readonly CheckBox _background = new() { Content = $"Keep running in the {(Platform.IsMac ? "menu bar" : "system tray")} when I close the window" };
    readonly CheckBox _login = new() { Content = "Start hidden in the " + (Platform.IsMac ? "menu bar" : "system tray") + " at sign-in" };
    readonly TextBlock _engineStatus = new() { TextWrapping = TextWrapping.Wrap };
    readonly ProgressBar _engineBar = new() { Classes = { "thin" }, Minimum = 0, Maximum = 1, Width = 300, HorizontalAlignment = HorizontalAlignment.Left, IsVisible = false };
    readonly TextBox _enginePath = new() { Watermark = "Found automatically" };
    readonly TextBox _ffPath = new() { Watermark = "Found automatically" };
    readonly Button _install = Ui.Button("Install engine", null, "accent");
    readonly Button _update = Ui.Button("Update engine");
    readonly Button _addDeno = Ui.Button("Add YouTube helper");
    readonly CheckBox _autoUpdate = new() { Content = "Check for new versions of ClipHarbor automatically" };
    static readonly string[] SponsorModes = { "", "mark", "remove" };
    readonly ComboBox _sponsor = new() { Width = 220, ItemsSource = new[] { "Off", "Mark them as chapters", "Cut them out" } };
    readonly CheckBox _autoInstall =new() { Content = "Install them automatically" };
    readonly CheckBox _autoEngine =new() { Content = "Keep the download engine up to date automatically" };
    readonly Button _checkApp = Ui.Button("Check now");
    readonly Button _updateApp = Ui.Button("Update now", null, "accent");
    /// <summary>"Update now" was pressed: the settings are saved and the main window updates ClipHarbor.</summary>
    public bool UpdateRequested { get; private set; }
    /// <summary>The language choice changed on Save; the main window offers a restart banner.</summary>
    public bool LanguageChanged { get; private set; }
    readonly TextBlock _appStatus = new() { Classes = { "sub" }, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 };

    /// <summary>A newer ClipHarbor found with "Check now"; the main window offers it after Settings closes.</summary>
    public UpdateInfo? FoundUpdate { get; private set; }
    CancellationTokenSource? _cts;
    bool _busyEngine;
    int _engineRefreshSeq;
    string? _versionedEnginePath;
    string _cachedEngineVersion = "";

    string LiveProxy => (_proxy.Text ?? "").Trim();
    string LiveEnginePath => (_enginePath.Text ?? "").Trim();
    string LiveFfmpegPath => (_ffPath.Text ?? "").Trim();

    // Only browsers that exist on this system. On Windows, Chrome-based browsers lock their sign-ins away
    // from other programs, so Firefox comes first and the rest are marked.
    static readonly (string key, string name)[] BrowserList = Platform.IsWindows
        ? new[] { ("", "Don't use"), ("firefox", "Firefox (recommended)"), ("chrome", "Chrome (may not work)"), ("edge", "Edge (may not work)"), ("brave", "Brave (may not work)"), ("opera", "Opera (may not work)"), ("vivaldi", "Vivaldi (may not work)"), ("chromium", "Chromium (may not work)") }
        : Platform.IsMac
        ? new[] { ("", "Don't use"), ("safari", "Safari"), ("chrome", "Chrome"), ("firefox", "Firefox"), ("edge", "Edge"), ("brave", "Brave"), ("opera", "Opera"), ("vivaldi", "Vivaldi"), ("chromium", "Chromium") }
        : new[] { ("", "Don't use"), ("firefox", "Firefox"), ("chrome", "Chrome"), ("chromium", "Chromium"), ("brave", "Brave"), ("edge", "Edge"), ("opera", "Opera"), ("vivaldi", "Vivaldi") };
    static readonly string[] Browsers = BrowserList.Select(b => b.key).ToArray();
    const double C = 220;

    public SettingsDialog(AppSettings s, int initialTab = TabGeneral) : base("Settings")
    {
        _s = s;
        _initialLang = s.Language ?? "";

        StackPanel MakePage() => new() { Margin = new Thickness(16, 16, 16, 18) };
        void Section(StackPanel page, string t, double topMargin = 0) => page.Children.Add(new TextBlock { Text = t, Classes = { "title" }, Margin = new Thickness(0, topMargin, 0, 10) });
        void Row(StackPanel page, string label, Control c, string? hint = null)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions(hint == null ? $"{C},*" : $"{C},Auto,*"), Margin = new Thickness(0, 0, 0, 10) };
            var l = Ui.Text(label);
            l.TextWrapping = TextWrapping.Wrap; l.Margin = new Thickness(0, 0, 8, 0); // translations can be longer than the English
            if (hint == null && !double.IsNaN(c.Width)) c.HorizontalAlignment = HorizontalAlignment.Left;
            Grid.SetColumn(c, 1);
            g.Children.AddRange(new Control[] { l, c });
            if (hint != null) { var h = Ui.Text(hint, "sub"); h.TextWrapping = TextWrapping.Wrap; h.Margin = new Thickness(10, 0, 0, 0); Grid.SetColumn(h, 2); g.Children.Add(h); }
            page.Children.Add(g);
        }
        void Check(StackPanel page, CheckBox c) { c.Margin = new Thickness(C, 0, 0, 4); page.Children.Add(c); }
        void PathRow(StackPanel page, string label, TextBox box, string pickerTitle)
        {
            var browse = Ui.Button("Browse…");
            browse.FontWeight = FontWeight.Normal;
            browse.Margin = new Thickness(10, 0, 0, 0);
            browse.Click += async (_, _) => await BrowseFile(box, pickerTitle);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(browse, 1);
            row.Children.AddRange(new Control[] { box, browse });
            Row(page, label, row);
        }

        // ---- General ----
        var general = MakePage();
        _theme.SelectedItem = s.Theme;
        if (_theme.SelectedIndex < 0) _theme.SelectedIndex = 0;
        // Show the look straight away; Cancel (or closing) goes back to the saved one.
        _theme.SelectionChanged += (_, _) => App.ApplyTheme(_theme.SelectedItem?.ToString() ?? "System");
        Closed += (_, _) => App.ApplyTheme(_s.Theme);
        Row(general, "Look", _theme);
        _language.SelectedIndex = Math.Max(0, Array.FindIndex(Lang.Choices, c => c.code == (s.Language ?? "")));
        Row(general, "Language", _language, "after restarting ClipHarbor");
        _parallel.Value = Math.Clamp(s.MaxConcurrent, 1, 32);
        Row(general, "Downloads at the same time", _parallel);
        _template.Text = s.FileNameTemplate;
        Row(general, "File names", _template);
        // The codes stay left to right; in a right-to-left language they line up under the box's right edge.
        general.Children.Add(Lang.LeftToRight(new TextBlock
        {
            Text = "Codes: %(title)s  %(uploader)s  %(upload_date)s  %(ext)s", Classes = { "sub", "small" }, Margin = new Thickness(C, -6, 0, 10),
            TextAlignment = Lang.IsRightToLeft ? TextAlignment.Right : TextAlignment.Left,
        }));
        _skip.IsChecked = s.SkipExisting; Check(general, _skip);
        _notify.IsChecked = s.NotifyWhenDone; Check(general, _notify);

        // ---- Downloading ----
        var downloading = MakePage();
        var (amount, kb) = ReadLimit(s.SpeedLimit);
        _limitUnit.SelectedIndex = kb ? 1 : 0;
        _limit.Increment = kb ? 100 : 1;
        _limit.Value = amount;
        _limitUnit.SelectionChanged += (_, _) => _limit.Increment = _limitUnit.SelectedIndex == 1 ? 100 : 1;
        var limitRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { _limit, _limitUnit } };
        Row(downloading, "Speed limit", limitRow, "per download · 0 = unlimited");
        _connections.Value = Math.Clamp(s.Connections, 1, 16);
        ToolTip.SetTip(_connections, "Many sites (Twitch, X, Reddit, Vimeo, livestreams) send a video in small pieces;\nthis many are downloaded at once. Normal YouTube videos come in one piece, so it changes little there.\nNot used while a speed limit is set.");
        Row(downloading, "Connections per download", _connections, "for sites that send video in pieces");
        _proxy.Text = s.Proxy;
        Row(downloading, "Proxy", _proxy);
        _cookies.Width = Platform.IsWindows ? 220 : 160;
        _cookies.ItemsSource = BrowserList.Select(b => b.name).ToList();
        _cookies.SelectedIndex = Math.Max(0, Array.IndexOf(Browsers, s.CookiesBrowser ?? ""));
        Row(downloading, "Use sign-in from browser", _cookies, "private or age-restricted videos");
        _premiumAudio.IsChecked = s.UseYouTubePremiumAudio;
        _premiumAudio.IsEnabled = _cookies.SelectedIndex > 0;
        _cookies.SelectionChanged += (_, _) => { _premiumAudio.IsEnabled = _cookies.SelectedIndex > 0; UpdateDenoHint(); RefreshEngine(); };
        _premiumAudio.IsCheckedChanged += (_, _) => { UpdateDenoHint(); RefreshEngine(); };
        ToolTip.SetTip(_premiumAudio, "Uses your chosen browser's sign-in on YouTube and YouTube Music so YouTube Premium's higher-bitrate audio (256 kbps) can be downloaded.\nNeeds YouTube Premium in that browser and Deno or Node.js for YouTube's checks. Falls back to normal audio if unavailable.");
        Check(downloading, _premiumAudio);
        var denoBtn = new Button { Content = "Install Deno", Classes = { "link" }, VerticalAlignment = VerticalAlignment.Center };
        denoBtn.Click += async (_, _) =>
        {
            _tabs.SelectedIndex = TabEngineAbout;
            if (_addDeno.IsVisible && _addDeno.IsEnabled) await Install(denoOnly: true);
            else if (_install.IsEnabled && !Platform.UpdatedBySystem) await Install();
        };
        _denoHintRow.Margin = new Thickness(C + 28, -2, 0, 8);
        _denoHintRow.Children.AddRange(new Control[] { Ui.Text("Needs the free Deno helper (~40 MB).", "sub", "small"), denoBtn });
        downloading.Children.Add(_denoHintRow);
        _sponsor.SelectedIndex = Math.Max(0, Array.IndexOf(SponsorModes, s.SponsorBlock ?? ""));
        ToolTip.SetTip(_sponsor, "Uses SponsorBlock (sponsor.ajay.app), where viewers mark paid promotions, self-promotion\nand \"like and subscribe\" reminders in YouTube videos. Needs the converter (ffmpeg).\nNot used when downloading only part of a video.");
        Row(downloading, "SponsorBlock", _sponsor, "skip sponsors in YouTube videos");
        _thumb.IsChecked = s.EmbedThumbnail; Check(downloading, _thumb);
        _meta.IsChecked = s.EmbedMetadata; Check(downloading, _meta);
        _hwEncode.IsChecked = s.HardwareEncoding; Check(downloading, _hwEncode);
        ToolTip.SetTip(_thumb, "Music players, file managers and phones show it as the file's picture.\nWorks for MP4, MKV, MP3, M4A, FLAC and OPUS.");
        ToolTip.SetTip(_meta, "Music and video players, and the file's Properties/Get Info, show these details.\nThe channel is saved as the artist.");
        ToolTip.SetTip(_hwEncode, "Uses NVENC, Quick Sync, AMD AMF or Apple VideoToolbox when fitting videos to a size limit.\nTurn off for slightly sharper two-pass CPU compression, or to keep your GPU free while gaming.");

        // ---- Subscriptions ----
        var subs = MakePage();
        _subHours.Value = Math.Clamp(s.SubscriptionCheckHours, 0, 168);
        Row(subs, "Check for new videos every", _subHours, "hours (0 = only when I ask)");
        _background.IsChecked = s.RunInBackground; Check(subs, _background);
        _login.IsChecked = s.StartAtLogin; Check(subs, _login);
        subs.Children.Add(new TextBlock { Text = "Checks only happen while ClipHarbor is running, so keep it in the tray to get new videos on time.", Classes = { "sub", "small" }, Margin = new Thickness(C, 0, 0, 4), TextWrapping = TextWrapping.Wrap, MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left });

        // ---- Engine & About ----
        var engineAbout = MakePage();
        Section(engineAbout, "Download engine");
        engineAbout.Children.Add(_engineStatus);
        _engineBar.Margin = new Thickness(0, 10, 0, 0);
        engineAbout.Children.Add(_engineBar);
        _autoEngine.IsChecked = s.UpdateEngineAutomatically;
        // The Flatpak and snap come with the engine and converter, so there's nothing to install (reinstalling
        // would swap the snap's engine, which can read Chrome's sign-in, for the plain download); the engine
        // still updates itself. The snap installs Deno like other systems.
        engineAbout.Children.Add(Platform.IsFlatpak
            ? new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 12, 0, 10), Children = { _update } }
            : Platform.IsSnap
            ? new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 12, 0, 10), Children = { _addDeno, _update } }
            : new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(0, 12, 0, 10), Children = { _install, _addDeno, _update } });
        _autoEngine.Margin = new Thickness(0, 0, 0, 14);
        ToolTip.SetTip(_autoEngine, "Video sites change often, and an old engine stops working on them.\nChecks when ClipHarbor starts and once a day, while nothing is downloading.");
        engineAbout.Children.Add(_autoEngine);
        _enginePath.Text = s.EnginePath; PathRow(engineAbout, $"Engine file ({Platform.Exe("yt-dlp")})", _enginePath, $"Choose {Platform.Exe("yt-dlp")}");
        _ffPath.Text = s.FfmpegPath; PathRow(engineAbout, $"Converter file ({Platform.Exe("ffmpeg")})", _ffPath, $"Choose {Platform.Exe("ffmpeg")}");
        _enginePath.TextChanged += (_, _) => RefreshEngine();
        _ffPath.TextChanged += (_, _) => RefreshEngine();
        _install.Click += async (_, _) => await Install();
        _addDeno.IsVisible = false; // RefreshEngine shows it once Deno/Node are known to be missing
        _addDeno.Click += async (_, _) => await Install(denoOnly: true);
        _update.Click += async (_, _) => await UpdateEngine();

        var sep = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 14) };
        sep.Bind(Border.BackgroundProperty, sep.GetResourceObservable("Line"));
        engineAbout.Children.Add(sep);

        Section(engineAbout, "About ClipHarbor");
        _appStatus.Text = $"Version {Updater.CurrentText}";
        _autoUpdate.IsChecked = s.CheckAppUpdates;
        _autoInstall.IsChecked = s.InstallAppUpdates;
        if (Platform.UpdatedBySystem)
        {
            _appStatus.Text = Platform.IsSnap
                ? $"Version {Updater.CurrentText}. Snap updates it automatically."
                : $"Version {Updater.CurrentText}. Updates come through your software center.";
            engineAbout.Children.Add(_appStatus);
        }
        else AddUpdateControls(engineAbout);

        TabItem Tab(string title, Control page) => new()
        {
            Header = Ui.Text(title),
            Content = new ScrollViewer
            {
                Height = 475,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = page,
            },
        };
        var tabs = _tabs = new TabControl
        {
            Margin = new Thickness(12, 8, 12, 0),
            Items =
            {
                Tab("General", general),
                Tab("Downloading", downloading),
                Tab("Subscriptions", subs),
                Tab("Engine & About", engineAbout),
            },
            SelectedIndex = Math.Clamp(initialTab, TabGeneral, TabEngineAbout),
        };

        var ok = Ui.Button("Save", null, "accent"); ok.MinWidth = 120; ok.HorizontalContentAlignment = HorizontalAlignment.Center;
        var cancel = Ui.Button("Cancel"); cancel.MinWidth = 100; cancel.HorizontalContentAlignment = HorizontalAlignment.Center;
        ok.Click += (_, _) => { Save(); Close(true); };
        cancel.Click += (_, _) => Close(false);

        var footer = new Border { Classes = { "bar" }, BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(24, 12), Child = Buttons(cancel, ok) };
        var dock = new DockPanel { Width = 780 };
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(tabs);
        Content = dock;

        RefreshEngine();
        Closed += (_, _) => _cts?.Cancel();

        void AddUpdateControls(StackPanel page)
        {
            _updateApp.IsVisible = false;
            _updateApp.Click += (_, _) => { Save(); UpdateRequested = true; Close(true); };
            page.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 0, 0, 10), Children = { _checkApp, _updateApp, _appStatus } });
            page.Children.Add(_autoUpdate);
            _autoInstall.IsEnabled = s.CheckAppUpdates;
            _autoInstall.Margin = new Thickness(28, 4, 0, 0);
            _autoUpdate.IsCheckedChanged += (_, _) => _autoInstall.IsEnabled = _autoUpdate.IsChecked == true;
            ToolTip.SetTip(_autoInstall, "New versions download in the background and start the next time ClipHarbor starts.\nWhile it's hidden in the tray with nothing to do, it restarts into the new version by itself.");
            page.Children.Add(_autoInstall);
            _checkApp.Click += async (_, _) =>
            {
                _checkApp.IsEnabled = false;
                _appStatus.Text = "Checking…";
                try
                {
                    FoundUpdate = await Updater.CheckAsync(CancellationToken.None, LiveProxy);
                    _appStatus.Text = FoundUpdate == null
                        ? $"Version {Updater.CurrentText}. You have the latest version."
                        : $"Version {FoundUpdate.Version.ToString(3)} is available (you have {Updater.CurrentText}).";
                }
                catch (Exception ex) { _appStatus.Text = "Couldn't check: " + ex.Message; }
                _checkApp.IsEnabled = true;
                // Found one: "Update now" takes the place of "Check now".
                _updateApp.IsVisible = FoundUpdate != null;
                _checkApp.IsVisible = FoundUpdate == null;
            };
        }
    }

    async Task BrowseFile(TextBox target, string title)
    {
        var start = await TryStartFolder(target.Text);
        var opts = new FilePickerOpenOptions { Title = Lang.T(title), AllowMultiple = false, SuggestedStartLocation = start };
        if (Platform.IsWindows)
            opts.FileTypeFilter = new[] { new FilePickerFileType("Programs") { Patterns = new[] { "*.exe" } }, FilePickerFileTypes.All };
        var picked = await StorageProvider.OpenFilePickerAsync(opts);
        var path = picked.FirstOrDefault()?.TryGetLocalPath();
        if (path != null) target.Text = path;
    }

    async Task<IStorageFolder?> TryStartFolder(string? path)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(path) ? null : (Directory.Exists(path) ? path : Path.GetDirectoryName(path));
            return string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) ? null : await StorageProvider.TryGetFolderFromPathAsync(dir);
        }
        catch { return null; }
    }

    void UpdateDenoHint() =>
        _denoHintRow.IsVisible = !Platform.IsFlatpak && _premiumAudio.IsEnabled && _premiumAudio.IsChecked == true && !Engine.HasJsRuntime;

    async void RefreshEngine()
    {
        UpdateDenoHint();
        if (_busyEngine) return;
        int seq = ++_engineRefreshSeq;
        // Looking for Deno/Node runs programs, so it happens off the UI thread. Until it answers, the buttons
        // can't be trusted (Add YouTube helper might install Deno that's already there), so they wait too.
        var probe = Engine.EnsureJsRuntimesAsync();
        if (!probe.IsCompleted)
        {
            _install.IsEnabled = _update.IsEnabled = _addDeno.IsEnabled = false;
            if (string.IsNullOrEmpty(_engineStatus.Text)) _engineStatus.Text = "Checking…";
        }
        try { await probe; } catch { }
        if (seq != _engineRefreshSeq || _busyEngine) return;
        UpdateDenoHint();
        var enginePath = LiveEnginePath;
        var ffPath = LiveFfmpegPath;
        var y = Engine.ResolveYtDlp(enginePath);
        var f = Engine.ResolveFfmpeg(ffPath);
        bool customEngineMissing = enginePath.Length > 0 && y == null;
        bool customFfmpegMissing = ffPath.Length > 0 && f == null;
        bool jsMissing = !Engine.HasJsRuntime && !Platform.IsFlatpak;

        _engineStatus.Classes.Set("warn", y == null || customFfmpegMissing || (jsMissing && _premiumAudio.IsEnabled && _premiumAudio.IsChecked == true));
        _engineStatus.Classes.Set("bad", false);

        if (customEngineMissing)
        {
            _engineStatus.Text = customFfmpegMissing
                ? "Those engine and converter files weren't found. Check the paths or clear them to find them automatically."
                : "That engine file wasn't found. Check the path or clear it to find one automatically.";
            _install.Content = "Install engine";
            _install.Classes.Set("accent", false);
            _install.IsEnabled = false;
            _update.IsEnabled = false;
            _addDeno.IsVisible = false;
            return;
        }

        if (y == null)
        {
            _engineStatus.Text = customFfmpegMissing
                ? "The download engine isn't installed yet, and that converter file wasn't found. Correct or clear the converter path before installing."
                : $"The download engine isn't installed yet. It's free and open source (yt-dlp, with ffmpeg for high quality and audio). Press Install to get it — {Engine.InstallSize}.";
            _install.Content = "Install engine";
            _install.Classes.Set("accent", !customFfmpegMissing);
            _install.IsEnabled = !customFfmpegMissing;
            _update.IsEnabled = false;
            _addDeno.IsVisible = false;
            return;
        }

        _update.IsEnabled = true;
        _install.IsEnabled = !customFfmpegMissing;
        _install.Content = f == null && !customFfmpegMissing ? "Add converter" : "Reinstall";
        _install.Classes.Set("accent", !customFfmpegMissing && f == null);
        // Deno gets its own button so Reinstall stays reachable when only the helper is missing.
        _addDeno.IsVisible = jsMissing && !customFfmpegMissing;
        _addDeno.IsEnabled = true;
        _addDeno.Classes.Set("accent", f != null && _premiumAudio.IsEnabled && _premiumAudio.IsChecked == true);

        string BaseStatus(string? ffResolved) =>
            customFfmpegMissing
                ? "Engine ready — that converter file wasn't found. Check the path or clear it to find one automatically."
                : ffResolved == null
                    ? "Engine ready — converter (ffmpeg) missing: 1080p+ and MP3 need it."
                    : jsMissing
                        ? "Engine ready with converter — YouTube helper (Deno) missing: needed for signed-in YouTube and Premium audio."
                        : "Engine ready with converter.";

        if (_versionedEnginePath == y && _cachedEngineVersion.Length > 0)
        {
            _engineStatus.Text = Lang.T(BaseStatus(f)) + "  " + Lang.T("Version {0}.", _cachedEngineVersion);
            return;
        }

        _engineStatus.Text = BaseStatus(f);
        var v = await Engine.EngineVersionAsync(enginePath);
        if (seq != _engineRefreshSeq || _busyEngine) return;
        _versionedEnginePath = y;
        _cachedEngineVersion = v;
        if (v.Length > 0) _engineStatus.Text = Lang.T(BaseStatus(Engine.ResolveFfmpeg(ffPath))) + "  " + Lang.T("Version {0}.", v);
    }

    void RestoreEngineButtons()
    {
        var enginePath = LiveEnginePath;
        var ffPath = LiveFfmpegPath;
        var y = Engine.ResolveYtDlp(enginePath);
        var f = Engine.ResolveFfmpeg(ffPath);
        bool customEngineMissing = enginePath.Length > 0 && y == null;
        bool customFfmpegMissing = ffPath.Length > 0 && f == null;
        _install.IsEnabled = !customEngineMissing && !customFfmpegMissing;
        _update.IsEnabled = y != null;
        _addDeno.IsEnabled = y != null && !customFfmpegMissing;
    }

    async Task Install(bool denoOnly = false)
    {
        if (_busyEngine) return;
        var y = Engine.ResolveYtDlp(LiveEnginePath);
        var f = Engine.ResolveFfmpeg(LiveFfmpegPath);
        if ((LiveEnginePath.Length > 0 && y == null) || (LiveFfmpegPath.Length > 0 && f == null)) return;
        if (y == null) denoOnly = false; // without an engine, install everything (that includes Deno)
        _busyEngine = true;
        ++_engineRefreshSeq;
        if (!denoOnly) { _versionedEnginePath = null; _cachedEngineVersion = ""; }
        using var cts = _cts = new CancellationTokenSource();
        _install.IsEnabled = _update.IsEnabled = _addDeno.IsEnabled = false;
        _engineBar.IsVisible = true;
        _engineStatus.Classes.Set("warn", false);
        var prog = new Progress<(string text, double frac)>(p => { _engineStatus.Text = p.text; _engineBar.Value = Math.Clamp(p.frac, 0, 1); });
        bool failed = false;
        string? denoErr = null;
        try
        {
            if (denoOnly) await Engine.InstallDenoAsync(prog, cts.Token, LiveProxy);
            else denoErr = await Engine.InstallEngineAsync(prog, true, cts.Token, LiveProxy, LiveFfmpegPath);
        }
        catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) { return; }
        catch (Exception ex) { _engineStatus.Text = "Couldn't install: " + (ex is OperationCanceledException ? "The download timed out." : ex.Message); _engineStatus.Classes.Set("bad", true); failed = true; }
        finally
        {
            if (_cts == cts) _cts = null;
            _busyEngine = false;
            _engineBar.IsVisible = false;
            RestoreEngineButtons();
        }
        if (!failed)
        {
            RefreshEngine();
            if (denoErr != null)
            {
                ++_engineRefreshSeq;
                _engineStatus.Classes.Set("warn", true);
                _engineStatus.Text = "Engine ready, but couldn't install YouTube helper (Deno): " + denoErr;
            }
        }
    }

    async Task UpdateEngine()
    {
        if (_busyEngine) return;
        _busyEngine = true;
        ++_engineRefreshSeq;
        _versionedEnginePath = null; _cachedEngineVersion = "";
        using var cts = _cts = new CancellationTokenSource();
        _install.IsEnabled = _update.IsEnabled = _addDeno.IsEnabled = false;
        _engineStatus.Classes.Set("warn", false);
        _engineStatus.Classes.Set("bad", false);
        _engineStatus.Text = "Checking for a newer engine…";
        try { _engineStatus.Text = await Engine.UpdateEngineAsync(cts.Token, LiveProxy, LiveEnginePath); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { _engineStatus.Text = ex.Message; }
        finally
        {
            if (_cts == cts) _cts = null;
            _busyEngine = false;
            RestoreEngineButtons();
        }
    }

    /// <summary>Reads a saved limit like "500K" or "2M" (older versions let any of these be typed) as an amount and unit.</summary>
    static (decimal amount, bool kb) ReadLimit(string? text)
    {
        var t = (text ?? "").Trim().ToUpperInvariant().Replace("/S", "").Replace("B", "").Replace(" ", "");
        if (t.Length == 0) return (0, false);
        char unit = char.IsLetter(t[^1]) ? t[^1] : ' ';
        if (unit != ' ') t = t[..^1];
        if (!decimal.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) || v <= 0) return (0, false);
        return unit switch
        {
            'G' => (v * 1024, false),
            'M' => (v, false),
            'K' => (v, true),
            _ => (Math.Max(1, Math.Round(v / 1024)), true), // plain bytes
        };
    }

    void Save()
    {
        var newEngine = (_enginePath.Text ?? "").Trim();
        var newFf = (_ffPath.Text ?? "").Trim();
        bool pathsChanged = _s.EnginePath != newEngine || _s.FfmpegPath != newFf;

        _s.Theme = _theme.SelectedItem?.ToString() ?? "System";
        _s.Language = Lang.Choices[Math.Max(0, _language.SelectedIndex)].code;
        LanguageChanged = !string.Equals(_s.Language ?? "", _initialLang, StringComparison.OrdinalIgnoreCase);
        _s.MaxConcurrent = (int)(_parallel.Value ?? 3);
        _s.Connections = (int)(_connections.Value ?? 4);
        _s.FileNameTemplate = string.IsNullOrWhiteSpace(_template.Text) ? "%(title)s.%(ext)s" : _template.Text.Trim();
        _s.SkipExisting = _skip.IsChecked == true;
        _s.NotifyWhenDone = _notify.IsChecked == true;
        var amount = Math.Round(_limit.Value ?? 0, 1);
        _s.SpeedLimit = amount <= 0 ? "" : amount.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + (_limitUnit.SelectedIndex == 1 ? "K" : "M");
        _s.Proxy = (_proxy.Text ?? "").Trim();
        _s.CookiesBrowser = Browsers[Math.Max(0, _cookies.SelectedIndex)];
        _s.UseYouTubePremiumAudio = _premiumAudio.IsEnabled && _premiumAudio.IsChecked == true;
        _s.SponsorBlock = SponsorModes[Math.Max(0, _sponsor.SelectedIndex)];
        _s.EmbedThumbnail = _thumb.IsChecked == true;
        _s.EmbedMetadata = _meta.IsChecked == true;
        _s.HardwareEncoding = _hwEncode.IsChecked == true;
        _s.SubscriptionCheckHours = (int)(_subHours.Value ?? 0);
        _s.RunInBackground = _background.IsChecked == true;
        _s.StartAtLogin = _login.IsChecked == true;
        _s.BackgroundAsked = true;
        _s.CheckAppUpdates = _autoUpdate.IsChecked == true;
        _s.UpdateEngineAutomatically = _autoEngine.IsChecked == true;
        _s.InstallAppUpdates = _autoInstall.IsChecked == true;
        _s.EnginePath = newEngine;
        _s.FfmpegPath = newFf;
        if (pathsChanged) Engine.ForgetTools();
    }
}
