using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ClipHarbor;

public class MainWindow : Window
{
    public static readonly WindowIcon AppIcon = new(AssetLoader.Open(new Uri("avares://ClipHarbor/assets/ClipHarbor.ico")));

    readonly AppState _state;
    readonly string? _shot;
    readonly Dictionary<string, CancellationTokenSource> _running = new();
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    readonly DispatcherTimer _subTimer = new() { Interval = TimeSpan.FromMinutes(1) };

    readonly NavBar _nav = new();
    readonly DownloadList _list = new();
    readonly SubscriptionsView _subs;
    readonly Border _banner = new() { Classes = { "banner" }, IsVisible = false, Padding = new Thickness(20, 10, 14, 10) };
    readonly TextBlock _bannerText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly ProgressBar _bannerBar = new() { Classes = { "thin" }, Minimum = 0, Maximum = 1, MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 12, 0), IsVisible = false };
    readonly Button _bannerBtn = Ui.Button("", null, "accent");
    readonly Button _bannerClose = Ui.IconButton(Icons.Close, "Close");
    readonly TextBlock _status = new() { Classes = { "sub" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Button _paste = Ui.Button("Paste Link", Icons.Link, "accent");
    readonly ToggleButton _smart = new() { Classes = { "flat" }, Content = Ui.Content("Smart Mode", Icons.Bolt) };
    readonly Button _smartEdit = Ui.IconButton(Icons.Edit, "Change what Smart Mode downloads");
    readonly Button _settings = Ui.IconButton(Icons.Sliders, "Settings");
    readonly TextBox _search = new() { Watermark = "Search downloads", Width = 240, VerticalAlignment = VerticalAlignment.Center };
    readonly Button _pauseAll = Ui.Button("Pause all", Icons.Pause);
    readonly Button _resumeAll = Ui.Button("Resume all", Icons.Play);
    readonly Button _clearDone = Ui.Button("Clear finished", Icons.Clear);
    Grid? _top;
    TextBlock? _smartLabel, _smartDot, _smartDesc;
    CancellationTokenSource? _analyzeCts, _batchCts, _updateCts;
    Action? _bannerAction;
    bool _dirty, _quitting, _workStarted, _installingEngine, _waitingForEngine, _drainingIncoming;
    readonly Queue<List<string>> _incoming = new();
    Task _incomingTask = Task.CompletedTask;
    const string EngineMissing = "\0ENGINE_MISSING";
    readonly Action _shutdown;
    readonly List<string> _startLinks;

    public MainWindow(AppState state, string? screenshotPath, List<string> links, Action shutdown)
    {
        _state = state;
        _shot = screenshotPath;
        _shutdown = shutdown;
        _startLinks = links;
        Engine.Settings = state.Settings;

        Title = "ClipHarbor — video & audio downloader";
        Icon = AppIcon;
        Width = 1200; Height = 760;
        MinWidth = 820; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        DragDrop.SetAllowDrop(this, true);
        if (_shot != null) ShowActivated = false;

        _subs = new SubscriptionsView(state, this) { IsVisible = false };

        _list.Source = state.Items;
        _list.ActionClicked += OnRowAction;
        _list.Opened += it => { if (it.Status == ItemStatus.Done) OpenFile(it); };
        _list.MenuRequested += () => BuildMenu().Open(_list.List);
        // (Avalonia can't drag to other apps on Linux.)
        if (OperatingSystem.IsWindows() || Platform.IsMac) _list.DragOut = DragOut;
        _list.List.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Delete || (Platform.IsMac && e.Key == Key.Back)) { _ = Remove(_list.Selected, false); e.Handled = true; }
            else if (e.Key == Key.Enter) { var one = _list.Selected.FirstOrDefault(); if (one?.Status == ItemStatus.Done) OpenFile(one); }
        };

        Content = BuildLayout();

        _tick.Tick += (_, _) => Tick();
        _subTimer.Tick += (_, _) => _ = _subs.AutoCheck();
        AddHandler(KeyDownEvent, OnKey, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(DragDrop.DragOverEvent, (_, e) => { e.DragEffects = e.DataTransfer.Contains(DataFormat.Text) ? DragDropEffects.Copy : DragDropEffects.None; });
        AddHandler(DragDrop.DropEvent, (_, e) => { var t = e.DataTransfer.TryGetText(); if (!string.IsNullOrWhiteSpace(t)) _ = AddLinks(t); });
        Closing += OnClosing;

        Navigate("all");
        Changed();
        CheckEngineBanner();
        _tick.Start();
        Opened += (_, _) =>
        {
            if (_shot != null) { _ = ScreenshotAsync(); return; }
            StartWork();
        };
    }

    // ---------------- background (tray) ----------------

    /// <summary>Starts subscription checks and handles links given at start. Runs once, shown or hidden.</summary>
    void StartWork()
    {
        if (_workStarted) return;
        _workStarted = true;
        _subTimer.Start();
        _subTimer.Tick += (_, _) =>
        {
            if (DateTime.Now - _lastUpdateCheck > TimeSpan.FromHours(24)) _ = CheckForUpdateAsync(manual: false);
            if (DateTime.Now - _lastEngineUpdate > TimeSpan.FromHours(24)) _ = UpdateEngineQuietlyAsync();
            if (_readyProgram != null && !IsVisible && Idle) RestartIntoUpdate(hidden: true);
        };
        if (_state.Settings.SubscriptionCheckHours > 0) _ = _subs.AutoCheck();
        if (_startLinks.Count > 0) _ = HandleIncoming(_startLinks);
        if (Updater.JustUpdated)
            ShowBanner($"ClipHarbor was updated to {Updater.CurrentText}.", "What's new", () => Platform.Open(Updater.CurrentReleasePage));
        _ = CheckForUpdateAsync(manual: false);
        _ = UpdateEngineQuietlyAsync();
    }

    DateTime _lastEngineUpdate = DateTime.MinValue;
    bool _engineUpdating;

    /// <summary>Sites change often and old yt-dlp versions stop working, so ClipHarbor keeps its own copy
    /// current. It waits while downloads run, since they use the program being replaced.</summary>
    async Task UpdateEngineQuietlyAsync()
    {
        if (_running.Count == 0) Engine.UseUpdatableFlatpakEngine();
        if (!_state.Settings.UpdateEngineAutomatically || _running.Count > 0) return;
        bool engine = Engine.IsOwnEngine || Engine.HasOldStaticFfmpeg;
        if (!engine && !Engine.HasOwnDeno) return;
        _lastEngineUpdate = DateTime.Now;
        string? v = null;
        if (engine)
        {
            _engineUpdating = true;
            try
            {
                v = await Engine.UpdateEngineQuietlyAsync(CancellationToken.None);
                // Older versions installed a converter twice the size; swap it for the shared build once.
                await Engine.MoveToSharedFfmpegAsync(CancellationToken.None);
            }
            finally { _engineUpdating = false; }
            if (v != null && !_banner.IsVisible) ShowBanner($"The download engine was updated to {v}.", null, null);
            if (v != null) _ = RefreshFooter();
        }
        // The YouTube helper too, about once a month (it keeps the date itself). Downloads don't wait for it:
        // the new copy only takes the old one's place at the end, and if that copy is busy it's tried again tomorrow.
        _ = Engine.UpdateDenoQuietlyAsync(CancellationToken.None);
    }

    // ---------------- app updates ----------------

    UpdateInfo? _update;
    DateTime _lastUpdateCheck = DateTime.MinValue;
    bool _updating, _quietUpdating, _showQuietUpdate, _restartAfterQuietUpdate;
    (string text, double frac)? _lastQuietProgress;

    static string FormatUpdateProgress(string text, double frac) =>
        text + (frac > 0 && frac < 1 ? $"  ({frac * 100:0}%)" : "");

    static string InitialUpdateText(UpdateInfo u) =>
        u.Size > 0 ? $"Downloading update: 0 B of {Fmt.Bytes(u.Size)}" : "Downloading update: 0 B";

    /// <summary>Looks for a newer release on GitHub. Automatic checks stay quiet unless one is found.</summary>
    public async Task CheckForUpdateAsync(bool manual)
    {
        if (Platform.UpdatedBySystem)
        {
            // Flatpak and snap update the app with the rest of the system (the ClipHarbor Flatpak repository, the Snap Store).
            if (manual) await Dialog.Info(this, "Updates", Platform.IsSnap
                ? $"This is version {Updater.CurrentText}. Snap updates it automatically, or run \"snap refresh clipharbor\"."
                : $"This is version {Updater.CurrentText}. Updates come through your software center (Discover or GNOME Software) or the \"flatpak update\" command.");
            return;
        }
        if (_readyProgram != null) { if (manual) ShowRestartBanner(); return; }
        if (_updating || (!manual && (!_state.Settings.CheckAppUpdates || Updater.IsTestBuild))) return;
        _lastUpdateCheck = DateTime.Now;
        try
        {
            _update = await Updater.CheckAsync(CancellationToken.None);
            if (_update != null && !manual && _state.Settings.InstallAppUpdates) await InstallQuietlyAsync(_update);
            else if (_update != null) { if (manual || !_banner.IsVisible) ShowUpdateBanner(); }
            else if (manual) await Dialog.Info(this, "Updates", $"You have the latest version of ClipHarbor ({Updater.CurrentText}).");
        }
        catch (Exception ex)
        {
            if (manual) await Dialog.Info(this, "Updates", "Couldn't check for updates: " + ex.Message);
        }
    }

    /// <summary>The new version, already in place on disk, waiting for a restart.</summary>
    string? _readyProgram;

    bool Idle => _running.Count == 0 && !_state.Items.Any(i => i.Status == ItemStatus.Queued);

    /// <summary>Downloads and puts a new version in place without asking. The running copy keeps going
    /// (it was moved aside), and the new one takes over at the next restart: right away when ClipHarbor
    /// is hidden in the tray with nothing to do, otherwise when the person chooses or next starts it.</summary>
    async Task InstallQuietlyAsync(UpdateInfo u)
    {
        var exe = Platform.AppPath ?? "";
        if (exe.Length == 0 || !Updater.CanInstall(u, exe)) { if (!_banner.IsVisible) ShowUpdateBanner(); return; }
        _updating = _quietUpdating = true; // also stops further checks: the update is on disk from here on
        _showQuietUpdate = _restartAfterQuietUpdate = false;
        _lastQuietProgress = null;
        var prog = new Progress<(string text, double frac)>(p =>
        {
            _lastQuietProgress = p;
            if (_showQuietUpdate) ShowBannerProgress(FormatUpdateProgress(p.text, p.frac), p.frac, p.frac <= 0);
        });
        try { _readyProgram = await Updater.InstallAsync(u, exe, prog, CancellationToken.None); }
        catch (Exception ex)
        {
            _updating = _quietUpdating = false;
            bool showErr = _showQuietUpdate;
            _showQuietUpdate = _restartAfterQuietUpdate = false;
            if (showErr) ShowBanner("Couldn't update: " + ex.Message, "Open download page", () => Platform.Open(u.PageUrl), true);
            else if (!_banner.IsVisible) ShowUpdateBanner();
            return;
        }
        _quietUpdating = false;
        bool restartNow = _restartAfterQuietUpdate;
        _showQuietUpdate = _restartAfterQuietUpdate = false;
        _readyVersion = u.Version.ToString(3);
        if (restartNow) RestartIntoUpdate(hidden: false);
        else if (!IsVisible && Idle) RestartIntoUpdate(hidden: true);
        else ShowRestartBanner();
    }

    string _readyVersion = "";

    void ShowRestartBanner() =>
        ShowBanner($"ClipHarbor {_readyVersion} is installed and starts next time.", "Restart now", () => RestartIntoUpdate(hidden: false));

    void RestartIntoUpdate(bool hidden)
    {
        if (_readyProgram is not { } program) return;
        _readyProgram = null;
        _quitting = true;
        SingleInstance.StopListening();
        foreach (var c in _running.Values) c.Cancel();
        foreach (var it in _state.Items.Where(i => i.Status == ItemStatus.Downloading)) it.Status = ItemStatus.Queued;
        _state.Save();
        Updater.Launch(program, hidden);
        Close();
        _shutdown();
    }

    void ShowUpdateBanner()
    {
        if (_update is not { } u) return;
        ShowBanner($"ClipHarbor {u.Version.ToString(3)} is available. You have {Updater.CurrentText}.", "Update now", () => _ = UpdateNowAsync());
    }

    /// <summary>Asks to install <see cref="_update"/> and restarts into it. Returns true if ClipHarbor is restarting
    /// (or took over an in-progress update to restart once it finishes); false if the app stays open.</summary>
    async Task<bool> UpdateNowAsync()
    {
        if (_readyProgram != null) { RestartIntoUpdate(hidden: false); return true; }
        if (_update is not { } u || (_updating && !_quietUpdating)) return false;
        var exe = Platform.AppPath ?? "";
        var notes = u.Notes.Trim();
        if (notes.Length > 800) notes = notes[..800].TrimEnd() + "…";
        bool canInstall = exe.Length > 0 && Updater.CanInstall(u, exe);
        var text = (notes.Length > 0 ? "What's new:\n" + notes + "\n\n" : "")
            + (canInstall
                ? "ClipHarbor will download the update, restart, and carry on. Running downloads pause and continue afterwards."
                : "ClipHarbor can't replace itself where it's installed, so the download page will open instead.");
        if (!await Dialog.Ask(this, $"Update to ClipHarbor {u.Version.ToString(3)}", text, canInstall ? "Update" : "Open download page", "Not now")) return false;
        if (!canInstall) { Platform.Open(u.PageUrl); return false; }

        // A background update may have finished or started while the confirmation dialog was open.
        if (_readyProgram != null) { RestartIntoUpdate(hidden: false); return true; }
        if (_updating)
        {
            if (_quietUpdating)
            {
                _showQuietUpdate = _restartAfterQuietUpdate = true;
                if (_lastQuietProgress is { } lp) ShowBannerProgress(FormatUpdateProgress(lp.text, lp.frac), lp.frac, lp.frac <= 0);
                else ShowBannerProgress(InitialUpdateText(u), 0, indeterminate: true);
                return true;
            }
            return false;
        }

        _updating = true;
        using var cts = _updateCts = new CancellationTokenSource();
        var token = cts.Token;
        bool active = true;
        ShowBannerProgress(InitialUpdateText(u), 0, indeterminate: true);
        var prog = new Progress<(string text, double frac)>(p =>
        {
            if (active && !token.IsCancellationRequested)
                ShowBannerProgress(FormatUpdateProgress(p.text, p.frac), p.frac, p.frac <= 0);
        });
        try
        {
            var program = await Updater.InstallAsync(u, exe, prog, token);
            active = false;
            // Hand over: save everything, start the new version, and close this one.
            _quitting = true;
            SingleInstance.StopListening();
            foreach (var c in _running.Values) c.Cancel();
            foreach (var it in _state.Items.Where(i => i.Status == ItemStatus.Downloading)) it.Status = ItemStatus.Queued;
            _state.Save();
            Updater.Launch(program);
            Close();
            _shutdown();
            return true;
        }
        catch (OperationCanceledException)
        {
            active = false;
            _updating = false;
            HideBanner();
            return false;
        }
        catch (Exception ex)
        {
            active = false;
            _updating = false;
            ShowBanner("Couldn't update: " + ex.Message, "Open download page", () => Platform.Open(u.PageUrl), true);
            return false;
        }
        finally
        {
            active = false;
            if (_updateCts == cts) _updateCts = null;
        }
    }

    /// <summary>Started at sign-in: work in the tray without showing the window.</summary>
    public void StartInBackground() => StartWork();

    public void ShowFromTray()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void CheckSubscriptionsNow() => _ = _subs.CheckNow();

    static string TrayName => Platform.IsMac ? "menu bar" : "system tray";

    /// <summary>The computer is signing out or shutting down: stop without asking anything. Running downloads
    /// go back in the queue, so they carry on when ClipHarbor next starts.</summary>
    public void EndForSessionEnd()
    {
        if (_quitting) return;
        _quitting = true;
        SingleInstance.StopListening();
        _updateCts?.Cancel();
        foreach (var c in _running.Values) c.Cancel();
        foreach (var it in _state.Items.Where(i => i.Status == ItemStatus.Downloading)) it.Status = ItemStatus.Queued;
        if (_shot == null) try { _state.Save(); } catch { }
    }

    /// <summary>Really ends the app: pauses running downloads (they resume next time) and saves.</summary>
    public async Task QuitAsync()
    {
        if (_quitting) return;
        if (_shot == null && _running.Count > 0)
        {
            ShowFromTray();
            if (!await Dialog.Ask(this, "ClipHarbor", "Downloads are still running. They'll pause and you can resume them next time. Quit now?", "Quit", "Keep downloading")) return;
        }
        _quitting = true;
        SingleInstance.StopListening();
        _updateCts?.Cancel();
        foreach (var c in _running.Values) c.Cancel();
        foreach (var it in _state.Items.Where(i => i.Status == ItemStatus.Downloading)) it.Status = ItemStatus.Paused;
        if (_shot == null) _state.Save();
        Close();
        _shutdown();
    }

    // ---------------- layout ----------------

    Control BuildLayout()
    {
        // top bar: no logo or name, the window's own title bar right above already has them
        _paste.Padding = new Thickness(18, 9); _paste.MinWidth = 140;
        _smart.Padding = new Thickness(18, 9);
        _settings.Width = _settings.Height = 38;
        _settings.Classes.Add("flat");
        ToolTip.SetTip(_paste, $"Download the link you copied ({(Platform.IsMac ? "⌘" : "Ctrl+")}V)");
        ToolTip.SetTip(_smart, "One click: download right away with your saved choices");
        _paste.Click += async (_, _) => await PasteFromClipboard();
        ShowSmart();
        _smart.Click += async (_, _) => await ToggleSmart();
        _smartEdit.Classes.Add("flat");
        _smartEdit.Width = _smartEdit.Height = 34;
        _smartEdit.Click += async (_, _) => await EditSmart();
        _settings.Click += async (_, _) => await OpenSettings();
        _search.TextChanged += (_, _) => { _list.Search = _search.Text ?? ""; if (_subs.IsVisible && _list.Search.Length > 0) Navigate("all"); else _list.Rebuild(); };

        var top = _top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto"), Height = 62 };
        _paste.Margin = new Thickness(12, 0, 0, 0); top.Children.Add(_paste);
        var smart = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { _smart, _smartEdit } };
        _smartEdit.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(smart, 1); top.Children.Add(smart);
        _search.Classes.Add("search");
        Grid.SetColumn(_search, 3); _search.Margin = new Thickness(10, 0); top.Children.Add(_search);
        Grid.SetColumn(_settings, 4); _settings.Margin = new Thickness(0, 0, 12, 0); top.Children.Add(_settings);
        foreach (var c in new Control[] { _paste, _smart, _settings }) c.VerticalAlignment = VerticalAlignment.Center;
        top.SizeChanged += (_, e) => FitSearch(e.NewSize.Width);
        var topBar = new Border { Classes = { "toolbar" }, BorderThickness = new Thickness(0, 0, 0, 1), Child = top };

        // sidebar
        _nav.Items.AddRange(new[]
        {
            new NavItem { Key = "all", Text = "All", Glyph = Icons.List },
            new NavItem { Key = "video", Text = "Videos", Glyph = Icons.Video },
            new NavItem { Key = "audio", Text = "Audio", Glyph = Icons.Music },
            new NavItem { Key = "gifs", Text = "GIFs", Glyph = Icons.Image },
            new NavItem { Key = "playlists", Text = "From playlists", Glyph = Icons.Playlist, WhenUsed = true },
            new NavItem { Key = "subs", Text = "Subscriptions", Glyph = Icons.Star },
            new NavItem { Key = "active", Text = "In progress", Glyph = Icons.Download, Status = true },
            new NavItem { Key = "failed", Text = "Needs attention", Glyph = Icons.Alert, Status = true },
        });
        _nav.FooterClicked += async () => await OpenSettings(SettingsDialog.TabEngineAbout);
        _ = RefreshFooter();
        _nav.Build();
        _nav.Selected += Navigate;

        // banner
        _bannerBtn.Margin = new Thickness(12, 0, 6, 0);
        _bannerBtn.VerticalAlignment = _bannerClose.VerticalAlignment = VerticalAlignment.Center;
        _bannerBtn.Click += (_, _) => _bannerAction?.Invoke();
        _bannerClose.Click += (_, _) =>
        {
            if (_waitingForEngine) _incoming.Clear();
            // Closing the list of unread links, or the "install the engine" message, means they're dealt with.
            bool closingWaiting = _failuresBanner || _setupBanner || _waitingForEngine;
            if (_failuresBanner) _linkFailures.Clear();
            if (_setupBanner || _waitingForEngine) _pendingEngineResume = null;
            _batchCts?.Cancel(); _analyzeCts?.Cancel(); _updateCts?.Cancel();
            _showQuietUpdate = _restartAfterQuietUpdate = false;
            HideBanner();
            // Another message was covering them: they come back, so links are never dropped unseen.
            if (!closingWaiting && _batchCts == null) ShowWaitingBanners();
        };
        var bannerContent = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { _bannerText, _bannerBar } };
        var bannerDock = new DockPanel();
        DockPanel.SetDock(_bannerClose, Dock.Right); DockPanel.SetDock(_bannerBtn, Dock.Right);
        bannerDock.Children.AddRange(new Control[] { _bannerClose, _bannerBtn, bannerContent });
        _banner.Child = bannerDock;
        _banner.MinHeight = 52;

        // bottom bar
        foreach (var b in new[] { _pauseAll, _resumeAll, _clearDone }) { b.FontWeight = FontWeight.Normal; b.Padding = new Thickness(12, 6); }
        _pauseAll.Click += (_, _) => { foreach (var it in _state.Items.Where(i => i.Status is ItemStatus.Downloading or ItemStatus.Queued).ToList()) Pause(it); Changed(); };
        _resumeAll.Click += (_, _) => { foreach (var it in _state.Items.Where(i => i.Status is ItemStatus.Paused or ItemStatus.Failed)) it.Status = ItemStatus.Queued; Changed(); };
        _clearDone.Click += (_, _) => { _state.Items.RemoveAll(i => i.Status is ItemStatus.Done or ItemStatus.Canceled); Changed(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center, Children = { _pauseAll, _resumeAll, _clearDone } };
        var bottomGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Height = 48, Margin = new Thickness(20, 0, 16, 0) };
        Grid.SetColumn(buttons, 1);
        bottomGrid.Children.AddRange(new Control[] { _status, buttons });
        var bottom = new Border { Classes = { "bar" }, BorderThickness = new Thickness(0, 1, 0, 0), Child = bottomGrid };

        // main area
        var main = new DockPanel { Classes = { "back" } };
        DockPanel.SetDock(topBar, Dock.Top); DockPanel.SetDock(_banner, Dock.Top); DockPanel.SetDock(bottom, Dock.Bottom);
        main.Children.AddRange(new Control[] { topBar, _banner, bottom, new Panel { Children = { _list, _subs } } });

        var root = new DockPanel { Classes = { "back" } };
        DockPanel.SetDock(_nav, Dock.Left);
        root.Children.AddRange(new Control[] { _nav, main });
        return root;
    }

    /// <summary>Whether the banner is the "install the engine" one (its text is translated, so it can't be recognized by it).</summary>
    bool _setupBanner;

    /// <summary>Links waiting for the engine. Covering their message with another one doesn't drop them:
    /// only ✕ on that message or reading them does.</summary>
    Func<Task>? _pendingEngineResume;

    void HideBanner()
    {
        _setupBanner = _waitingForEngine = _failuresBanner = false;
        _bannerBar.IsVisible = false;
        _bannerBar.IsIndeterminate = false;
        _bannerBar.Classes.Set("finishing", false);
        _bannerBar.Value = 0;
        _banner.IsVisible = false;
    }

    void ShowBanner(string text, string? button, Action? action, bool warn = false)
    {
        _setupBanner = _waitingForEngine = _failuresBanner = false;
        _bannerBar.IsVisible = false;
        _bannerBar.IsIndeterminate = false;
        _bannerBar.Classes.Set("finishing", false);
        _bannerBar.Value = 0;
        _bannerText.Text = text;
        _banner.Classes.Set("warn", warn);
        _bannerBtn.IsVisible = button != null;
        if (button != null) _bannerBtn.Content = button;
        _bannerAction = action;
        _banner.IsVisible = true;
    }

    void ShowBannerProgress(string text, double frac, bool indeterminate = false)
    {
        _setupBanner = _failuresBanner = false;
        _banner.Classes.Set("warn", false);
        _bannerBtn.IsVisible = false;
        _bannerAction = null;
        _bannerText.Text = text;
        _bannerBar.IsIndeterminate = indeterminate;
        _bannerBar.Value = Math.Clamp(frac, 0, 1);
        _bannerBar.Classes.Set("finishing", !indeterminate && frac >= 1);
        _bannerBar.IsVisible = true;
        _banner.IsVisible = true;
    }

    // ---------------- navigation ----------------

    void Navigate(string key)
    {
        _nav.SelectedKey = key;
        _nav.Refresh();
        bool subs = key == "subs";
        _subs.IsVisible = subs;
        _list.IsVisible = !subs;
        _list.Filter = key switch
        {
            "active" => i => i.Status is ItemStatus.Downloading or ItemStatus.Queued or ItemStatus.Paused,
            "failed" => i => i.Status is ItemStatus.Failed or ItemStatus.Canceled,
            "video" => i => i.Options.Kind == MediaKind.Video && !IsAnimation(i) && (!i.Direct || VideoExt.Contains(FileExt(i))),
            "audio" => i => i.Options.Kind == MediaKind.Audio,
            "gifs" => IsAnimation,
            "playlists" => i => i.Playlist.Length > 0,
            _ => _ => true,
        };
        (_list.EmptyIcon, _list.EmptyTitle, _list.EmptyHint) = key switch
        {
            "active" => (Icons.Download, "Nothing downloading right now", "New downloads appear here while they run."),
            "failed" => (Icons.Check, "Everything went fine", "Downloads that run into a problem show up here."),
            "video" => (Icons.Video, "No videos yet", "Downloaded videos appear here."),
            "audio" => (Icons.Music, "No audio yet", "Choose Audio only when downloading to save MP3, M4A, Opus or FLAC."),
            "gifs" => (Icons.Image, "No GIFs yet", "Choose GIF / WebP when downloading, or right-click a finished video and choose Make a GIF."),
            "playlists" => (Icons.Playlist, "No playlist downloads yet", "Paste a playlist or channel link to download multiple videos at once."),
            _ => (Icons.Download, "Copy a video link, then press Paste Link", "Or drag and drop a link anywhere in this window."),
        };
        _list.Rebuild();
        if (subs) _subs.Rebuild();
    }

    void UpdateCounts()
    {
        var items = _state.Items;
        _nav.SetCount("active", items.Count(i => i.Status is ItemStatus.Downloading or ItemStatus.Queued or ItemStatus.Paused));
        _nav.SetCount("failed", items.Count(i => i.Status is ItemStatus.Failed));
        _nav.SetCount("playlists", items.Count(i => i.Playlist.Length > 0));
        _pauseAll.IsVisible = items.Any(i => i.Status is ItemStatus.Downloading or ItemStatus.Queued);
        _resumeAll.IsVisible = items.Any(i => i.Status is ItemStatus.Paused or ItemStatus.Failed);
        _clearDone.IsEnabled = items.Any(i => i.Status is ItemStatus.Done or ItemStatus.Canceled);
    }

    // ---------------- adding links ----------------

    async Task PasteFromClipboard()
    {
        string text = "";
        try { if (Clipboard != null) text = await Clipboard.TryGetTextAsync() ?? ""; } catch { }
        if (Engine.ExtractUrls(text).Count == 0)
        {
            var p = new PromptDialog("Paste a link", "Copy a link from your browser, or type it here:", "", "https://...");
            if (await p.ShowDialog<bool?>(this) != true) return;
            text = p.Value;
            if (string.IsNullOrWhiteSpace(text)) return;
        }
        await AddLinks(text);
    }

    /// <summary>Links given on the command line, by a second start, or sent from the browser (clipharbor://).
    /// Serialized so rapid hand-offs never cancel one another while being analyzed.</summary>
    public Task HandleIncoming(IEnumerable<string> links)
    {
        var list = links.Where(l => !string.IsNullOrWhiteSpace(l)).ToList();
        if (list.Count == 0) return Task.CompletedTask;
        _incoming.Enqueue(list);
        if (_waitingForEngine || _installingEngine) return Task.CompletedTask;
        return EnsureIncomingDraining();
    }

    Task EnsureIncomingDraining()
    {
        if (_drainingIncoming) return _incomingTask;
        _drainingIncoming = true;
        var task = DrainIncomingAsync();
        if (_drainingIncoming) _incomingTask = task;
        return task;
    }

    async Task DrainIncomingAsync()
    {
        try
        {
            while (_incoming.Count > 0 && !_quitting)
            {
                var batch = _incoming.Dequeue();
                await ProcessIncomingAsync(batch);
                // Pause draining while waiting for one-time engine setup; InstallEngine resumes it.
                if (_waitingForEngine || _installingEngine) break;
            }
        }
        finally
        {
            _drainingIncoming = false;
            _incomingTask = Task.CompletedTask;
        }
    }

    void PrependIncoming(List<string> rest)
    {
        if (rest.Count == 0) return;
        var existing = _incoming.ToList();
        _incoming.Clear();
        _incoming.Enqueue(rest);
        foreach (var b in existing) _incoming.Enqueue(b);
    }

    async Task ProcessIncomingAsync(List<string> links)
    {
        var plain = new List<string>();
        for (int i = 0; i < links.Count; i++)
        {
            var l = links[i];
            if (!BrowserLink.IsLink(l)) { plain.Add(l); continue; }
            if (!BrowserLink.TryParse(l, out var url, out var gif))
            {
                ShowBanner("The browser sent a link ClipHarbor couldn't read.", null, null, true);
                continue;
            }
            if (!gif) { plain.Add(url); continue; }
            // "Make a GIF": the usual choices, switched to GIF (or the WebP picked last time).
            var s = _state.Settings;
            var o = (s.SmartMode ? s.SmartOptions : s.LastOptions).Clone();
            if (o.Kind != MediaKind.Animation)
            {
                o.Kind = MediaKind.Animation;
                o.Format = s.LastOptions.Kind == MediaKind.Animation ? s.LastOptions.Format : "gif";
                o.AnimationWidth = s.LastOptions.Kind == MediaKind.Animation ? s.LastOptions.AnimationWidth : 480;
            }
            if (await AnalyzeAndQueue(url, o, quiet: s.SmartMode) == EngineMissing)
            {
                var rest = new List<string>(plain);
                if (i + 1 < links.Count) rest.AddRange(links.GetRange(i + 1, links.Count - (i + 1)));
                PrependIncoming(rest);
                return;
            }
        }
        if (plain.Count > 0) await AddLinks(string.Join("\n", plain));
    }

    public async Task AddLinks(string text)
    {
        var urls = Engine.ExtractUrls(text);
        if (urls.Count == 0)
        {
            ShowBanner("That doesn't look like a link. Copy the address of a video page and try again.", null, null, true);
            return;
        }
        if (urls.Count == 1)
        {
            await AnalyzeAndQueue(urls[0], _state.Settings.SmartMode ? _state.Settings.SmartOptions : null, quiet: _state.Settings.SmartMode);
            return;
        }
        var preset = _state.Settings.SmartOptions;
        if (!_state.Settings.SmartMode)
        {
            // several links: one choice for all
            var d = new OptionsDialog(null, _state.Settings.LastOptions, $"Download {urls.Count} links");
            if (await d.ShowDialog<bool?>(this) != true) return;
            _state.Settings.LastOptions = d.Usual.Clone();
            preset = d.Result.Clone();
        }
        await AddBatch(urls, preset);
    }

    /// <summary>One link (or one batch) is looked at at a time. A link pasted, or sent from the browser, while
    /// another is being read waits its turn instead of cancelling it, so a batch is never cut short.</summary>
    readonly SemaphoreSlim _linkGate = new(1, 1);

    /// <summary>Links from batches that couldn't be read and haven't been dealt with yet. They stay listed
    /// (behind "Details") until they're tried again or the banner is closed, even if more links come in meanwhile.</summary>
    readonly List<(string url, string why, DownloadOptions preset)> _linkFailures = new();
    bool _failuresBanner;

    void ShowFailuresBanner()
    {
        if (_linkFailures.Count == 0) return;
        ShowBanner(_linkFailures.Count == 1 ? "1 link couldn't be read." : Lang.T("{0} links couldn't be read.", _linkFailures.Count), "Details", async () =>
        {
            var failed = _linkFailures.ToList();
            var text = string.Join("\n\n", failed.Select(f => Shorten(f.url) + "\n" + Lang.T(f.why)));
            if (!await Dialog.Ask(this, "Links that couldn't be read", Lang.Keep(text), "Try them again", "Close")) return;
            foreach (var f in failed) _linkFailures.Remove(f);
            HideBanner();
            // One batch, so ✕ stops all of them; each link keeps the choices it was pasted with.
            await AddBatch(failed.Select(f => (f.url, f.preset)).ToList());
        }, true);
        _failuresBanner = true;
    }

    Task AddBatch(List<string> urls, DownloadOptions preset)
    {
        var p = preset.Clone();
        return AddBatch(urls.Select(u => (u, p)).ToList());
    }

    /// <summary>Brings back what's still waiting on the user after another message was closed or replaced:
    /// links waiting for the engine first, then links that couldn't be read.</summary>
    void ShowWaitingBanners()
    {
        if (_quitting || _installingEngine) return;
        if (_pendingEngineResume != null && !Engine.HasEngine) ShowMissingEngineBanner(_pendingEngineResume);
        else if (_linkFailures.Count > 0) ShowFailuresBanner();
    }

    async Task AddBatch(List<(string url, DownloadOptions preset)> links)
    {
        await _linkGate.WaitAsync();
        try { await AddBatchCore(links); }
        finally { _linkGate.Release(); }
    }

    /// <summary>Several links, one after another, each with its own choices. ✕ on the banner stops all of them,
    /// and the links that couldn't be read are listed at the end (not just the last one's error).</summary>
    async Task AddBatchCore(List<(string url, DownloadOptions preset)> links)
    {
        using var batch = _batchCts = new CancellationTokenSource();
        try
        {
            int added = 0;
            for (int i = 0; i < links.Count && !batch.IsCancellationRequested; i++)
            {
                var (url, preset) = links[i];
                var why = await AnalyzeAndQueue(url, preset, quiet: true, Lang.T("Looking at link {0} of {1}…", i + 1, links.Count), batch.Token);
                if (why == EngineMissing)
                {
                    // Keep all unprocessed links with their choices so installing/fixing the engine resumes them.
                    var remaining = links.GetRange(i, links.Count - i);
                    WaitForEngine(() => AddBatch(remaining));
                    return;
                }
                if (why != null) _linkFailures.Add((url, why, preset));
                else if (!batch.IsCancellationRequested) added++;
            }
            if (batch.IsCancellationRequested)
            {
                if (_setupBanner) return;
                if (_linkFailures.Count > 0) ShowFailuresBanner();
                else ShowBanner(Lang.T("Stopped. {0} of {1} links were added.", added, links.Count), null, null);
                return;
            }
            if (_linkFailures.Count > 0) ShowFailuresBanner();
            else if (!_banner.IsVisible) ShowWaitingBanners();
        }
        finally
        {
            if (_batchCts == batch) _batchCts = null;
        }
    }

    /// <summary>Reads a link and adds it to the list, after any link or batch already being read.</summary>
    Task<string?> AnalyzeAndQueue(string url, DownloadOptions? preset, bool quiet) => AnalyzeAndQueue(url, preset, quiet, null, default);

    async Task<string?> AnalyzeAndQueue(string url, DownloadOptions? preset, bool quiet, string? counter, CancellationToken batch)
    {
        // Inside a batch the batch already holds the turn.
        if (counter != null) return await AnalyzeAndQueueCore(url, preset, quiet, counter, batch);
        await _linkGate.WaitAsync();
        try { return await AnalyzeAndQueueCore(url, preset, quiet, null, default); }
        finally { _linkGate.Release(); }
    }

    /// <summary>Reads a link and adds it to the list. In a batch (counter given), errors aren't shown
    /// but returned, so the batch can list them all at the end.</summary>
    async Task<string?> AnalyzeAndQueueCore(string url, DownloadOptions? preset, bool quiet, string? counter, CancellationToken batch)
    {
        _analyzeCts?.Cancel();
        using var cts = _analyzeCts = CancellationTokenSource.CreateLinkedTokenSource(batch);
        try
        {
            ShowBanner(counter != null ? Lang.Keep(counter + "  " + Shorten(url)) : "Looking at the link…  " + Shorten(url), null, null);
            LinkInfo info;
            try { info = await Engine.AnalyzeAsync(url, cts.Token); }
            catch (OperationCanceledException) { return null; }
            catch (InvalidOperationException ex) when (ex.Message == "ENGINE_MISSING")
            {
                if (counter != null) return EngineMissing;
                var savedPreset = preset?.Clone();
                WaitForEngine(() => AnalyzeAndQueue(
                    url,
                    savedPreset ?? (_state.Settings.SmartMode ? _state.Settings.SmartOptions : null),
                    savedPreset != null ? quiet : _state.Settings.SmartMode));
                return EngineMissing;
            }
            catch (SignInNeededException ex)
            {
                if (counter != null) return ex.Message;
                // Settings first, then try the link again with the new sign-in choice (only if saved).
                ShowBanner(ex.Message, "Open Settings", async () => { if (await OpenSettings(SettingsDialog.TabDownloading)) await AnalyzeAndQueue(url, preset, quiet); }, true);
                return null;
            }
            catch (Exception ex)
            {
                if (counter != null) return ex.Message;
                ShowBanner("Couldn't read that link: " + ex.Message, "Try again", () => _ = AnalyzeAndQueue(url, preset, quiet), true);
                return null;
            }
            if (cts.IsCancellationRequested) return null;
            HideBanner();

            DownloadOptions opts;
            List<PlaylistEntry> entries;
            string fileName = "";
            double clipStart = -1, clipEnd = -1;
            if (preset != null && quiet)
            {
                opts = preset.Clone();
                entries = info.Entries;
            }
            else
            {
                var d = new OptionsDialog(info, preset ?? _state.Settings.LastOptions, info.IsPlaylist ? "Download playlist" : "Download");
                if (await d.ShowDialog<bool?>(this) != true) return null;
                opts = d.Result.Clone();
                entries = d.ChosenEntries;
                fileName = d.FileName;
                clipStart = d.ClipStart; clipEnd = d.ClipEnd;
                _state.Settings.LastOptions = d.Usual.Clone();
            }
            Queue(info, opts, entries, fileName: fileName, clipStart: clipStart, clipEnd: clipEnd);
            return null;
        }
        finally
        {
            if (_analyzeCts == cts) _analyzeCts = null;
            // Links waiting for the engine, or a batch's unread links, come back into view after a single link
            // that came in afterwards, however it ended (added, choices canceled, stopped with ✕),
            // unless another message is showing.
            if (counter == null && !_banner.IsVisible) ShowWaitingBanners();
        }
    }

    public void Queue(LinkInfo info, DownloadOptions opts, List<PlaylistEntry> entries, string? playlistName = null, string fileName = "", double clipStart = -1, double clipEnd = -1)
    {
        // A part of a video gets its own name, so it never replaces (or is skipped as) the whole video.
        bool clip = clipStart >= 0 && clipEnd > clipStart;
        if (clip && fileName.Length == 0)
            fileName = Engine.ClipFileName(info.Title, clipStart, clipEnd);
        if (info.IsPlaylist)
        {
            var name = playlistName ?? (info.Title.Length > 0 ? info.Title : "Playlist");
            var t = DateTime.Now;
            int k = 0;
            foreach (var e in entries)
            {
                _state.Items.Add(new DownloadItem
                {
                    Url = e.Url, Title = e.Title, Uploader = e.Uploader.Length > 0 ? e.Uploader : info.Uploader, ThumbnailUrl = e.Thumbnail,
                    DurationSeconds = e.Duration, Playlist = name, Options = opts.Clone(), Added = t.AddMilliseconds(-(k++)), UseSignIn = info.NeedsSignIn,
                });
            }
            if (_shot == null && _state.Settings.SmartMode) ShowBanner($"Added {entries.Count} videos from “{name}”.", null, null);
        }
        else
        {
            var itemOpts = opts.Clone();
            // Don't carry a saved Subtitles default onto a single video that listed no captions (or a direct file).
            if (info.IsDirectFile || info.SubtitleLangs.Count + (itemOpts.SkipAutoSubtitles ? 0 : info.AutoSubtitleLangs.Count) == 0)
                itemOpts.Subtitles = false;
            bool audioFallback = itemOpts.Kind != MediaKind.Animation && info.AudioFallback != AudioFallbackKind.None;
            _state.Items.Add(new DownloadItem
            {
                Url = info.Url, Title = fileName.Length > 0 ? fileName : info.Title, Uploader = info.Uploader, ThumbnailUrl = info.Thumbnail,
                DurationSeconds = clip ? clipEnd - clipStart : info.Duration, ClipStart = clip ? clipStart : -1, ClipEnd = clip ? clipEnd : -1,
                Options = itemOpts, Direct = info.IsDirectFile, TotalBytes = info.DirectSize, UseSignIn = info.NeedsSignIn,
                AudioFallback = audioFallback ? info.AudioFallback : AudioFallbackKind.None, SkipPremiumAudio = audioFallback, FileName = fileName,
            });
        }
        if (_nav.SelectedKey is "failed" or "subs") Navigate("all");
        Changed();
    }

    async Task InstallEngine(Func<Task>? resumeAfter)
    {
        resumeAfter ??= _pendingEngineResume;
        if (Engine.MissingCustomEngine) { ShowMissingEngineBanner(resumeAfter); return; }
        if (_installingEngine) return;
        _installingEngine = true;
        _waitingForEngine = false;
        _pendingEngineResume = null;
        bool active = true;
        ShowBannerProgress("Installing download engine — " + Lang.T("Downloading…"), 0, indeterminate: true);
        var prog = new Progress<(string text, double frac)>(p =>
        {
            if (!active) return;
            var label = "Installing download engine — " + Lang.T(p.text) + (p.frac > 0 && p.frac < 1 ? $"  ({p.frac * 100:0}%)" : "");
            ShowBannerProgress(label, p.frac, p.frac <= 0);
        });
        try
        {
            var denoErr = await Engine.InstallEngineAsync(prog, true, CancellationToken.None);
            active = false;
            _installingEngine = false;
            if (denoErr != null)
                ShowBanner("Download engine installed, but the YouTube helper (Deno) couldn't be installed: " + denoErr, "Try again", () => _ = InstallDeno(), true);
            else
                ShowBanner("Download engine installed. You're all set.", null, null);
            _ = RefreshFooter();
            resumeAfter = Chain(resumeAfter, TakeResumeAfterInstall());
            if (resumeAfter != null) await resumeAfter();
            if (_incoming.Count > 0 && !_quitting && !_waitingForEngine) await EnsureIncomingDraining();
            if (denoErr != null && !_banner.IsVisible)
                ShowBanner("Download engine installed, but the YouTube helper (Deno) couldn't be installed: " + denoErr, "Try again", () => _ = InstallDeno(), true);
        }
        catch (Exception ex)
        {
            active = false;
            _installingEngine = false;
            resumeAfter = Chain(resumeAfter, TakeResumeAfterInstall());
            ShowBanner("Couldn't install the engine: " + ex.Message, "Try again", () => _ = InstallEngine(resumeAfter), true);
            _setupBanner = true;
            _pendingEngineResume = resumeAfter;
            _waitingForEngine = resumeAfter != null || _incoming.Count > 0;
        }
    }

    /// <summary>The ClipHarbor and engine versions at the bottom of the sidebar.</summary>
    async Task RefreshFooter()
    {
        var app = "ClipHarbor " + Updater.CurrentText;
        if (!Engine.HasEngine) { _nav.SetFooter(app, Engine.MissingCustomEngine ? "Custom engine file not found" : "Download engine not installed"); return; }
        var v = await Engine.EngineVersionAsync();
        _nav.SetFooter(app, v.Length > 0 ? Lang.T("Download engine: {0}", v) : "Download engine");
    }

    bool NeedsDenoBanner => Engine.HasEngine && _state.Settings.UseYouTubePremiumAudio
        && !string.IsNullOrWhiteSpace(_state.Settings.CookiesBrowser)
        && !Engine.HasJsRuntime && !Platform.IsFlatpak;

    async Task InstallDeno()
    {
        if (_installingEngine) return;
        _installingEngine = true;
        bool active = true;
        ShowBannerProgress("Installing YouTube helper — " + Lang.T("Downloading…"), 0, indeterminate: true);
        var prog = new Progress<(string text, double frac)>(p =>
        {
            if (!active) return;
            var label = "Installing YouTube helper — " + Lang.T(p.text) + (p.frac > 0 && p.frac < 1 ? $"  ({p.frac * 100:0}%)" : "");
            ShowBannerProgress(label, p.frac, p.frac <= 0);
        });
        try
        {
            await Engine.InstallDenoAsync(prog, CancellationToken.None);
            active = false;
            _installingEngine = false;
            ShowBanner("YouTube helper (Deno) installed. You're all set.", null, null);
        }
        catch (Exception ex)
        {
            active = false;
            _installingEngine = false;
            ShowBanner("Couldn't install the YouTube helper: " + ex.Message, "Try again", () => _ = InstallDeno(), true);
        }
        // Links that found no engine meanwhile (it was removed while Deno installed) aren't forgotten.
        if (TakeResumeAfterInstall() is { } waiting) WaitForEngine(waiting);
        if (_incoming.Count > 0 && !_quitting && !_waitingForEngine) await EnsureIncomingDraining();
    }

    void CheckEngineBanner()
    {
        if (!Engine.HasEngine) ShowMissingEngineBanner(null);
        else _ = ShowDenoBannerIfNeededAsync();
    }

    /// <summary>Looks for Deno/Node off the UI thread, then offers the helper if Premium audio needs it.</summary>
    async Task ShowDenoBannerIfNeededAsync()
    {
        try { await Engine.EnsureJsRuntimesAsync(); } catch { return; }
        if (_quitting || _installingEngine || !NeedsDenoBanner) return;
        if (_banner.IsVisible && !_setupBanner) return;
        ShowBanner("YouTube Premium audio needs the free Deno helper (~40 MB).", "Install Deno", () => _ = InstallDeno(), true);
        _setupBanner = true;
    }

    /// <summary>Links that found no engine while it was being installed; they're read once it's in.</summary>
    Func<Task>? _resumeAfterInstall;

    Func<Task>? TakeResumeAfterInstall()
    {
        var r = _resumeAfterInstall;
        _resumeAfterInstall = null;
        return r;
    }

    static Func<Task>? Chain(Func<Task>? first, Func<Task>? then) =>
        first == null ? then : then == null ? first : async () => { await first(); await then(); };

    /// <summary>A link or batch found no engine: it's read again once the engine is in, together with any
    /// others already waiting (they queue up rather than replace each other).</summary>
    void WaitForEngine(Func<Task> resume)
    {
        if (_installingEngine)
        {
            // Don't cover the install's progress: these links wait for it to finish.
            _resumeAfterInstall = Chain(_resumeAfterInstall, resume);
            return;
        }
        ShowMissingEngineBanner(Chain(_pendingEngineResume, resume));
    }

    void ShowMissingEngineBanner(Func<Task>? resumeAfter)
    {
        resumeAfter ??= _pendingEngineResume; // never forget links already waiting
        if (Engine.MissingCustomEngine)
        {
            ShowBanner("The custom download engine file wasn't found. Fix or clear its path in Settings.",
                "Open Settings", () => _ = OpenSettings(SettingsDialog.TabEngineAbout), true);
            _setupBanner = true;
            _pendingEngineResume = resumeAfter;
            _waitingForEngine = resumeAfter != null;
            return;
        }
        if (resumeAfter == null)
        {
            ShowBanner("One-time setup: install the free download engine to save videos from YouTube and 1,000+ other sites. Direct file links work already.",
                "Install engine", () => _ = InstallEngine(null), true);
            _setupBanner = true;
            return;
        }
        ShowBanner($"To download from video sites, install the free download engine first (one time, {Engine.InstallSize}).",
            "Install now", () => _ = InstallEngine(resumeAfter), true);
        _setupBanner = _waitingForEngine = true;
        _pendingEngineResume = resumeAfter;
    }

    static string Shorten(string u) => u.Length > 70 ? u[..67] + "…" : u;

    /// <summary>Shrinks the search box (and compacts Smart Mode when on) when the bar is narrower, so both
    /// search (Ctrl+F) and Settings stay visible down to the window's MinWidth.</summary>
    void FitSearch(double width)
    {
        if (width <= 0) return;
        if (_state.Settings.SmartMode)
        {
            bool wide = width >= 860;
            if (_smartLabel != null) _smartLabel.IsVisible = wide;
            if (_smartDot != null) _smartDot.IsVisible = wide;
            if (_smartDesc != null) _smartDesc.MaxWidth = wide ? 160 : width >= 660 ? 125 : 105;
            _search.Width = Math.Clamp(width - (wide ? 660 : 500), 130, 240);
        }
        else
        {
            _search.Width = Math.Clamp(width - 440, 160, 240);
        }
    }

    /// <summary>While Smart Mode is on, its button says what links download as ("Smart Mode · MP4 · 1080p"),
    /// with a pencil next to it to change that.</summary>
    void ShowSmart()
    {
        bool on = _state.Settings.SmartMode;
        _smart.IsChecked = on;
        _smartEdit.IsVisible = on;
        if (!on)
        {
            _smartLabel = _smartDot = _smartDesc = null;
            _smart.Content = Ui.Content("Smart Mode", Icons.Bolt);
            if (_top != null) FitSearch(_top.Bounds.Width);
            return;
        }
        _smartLabel = new TextBlock { Text = "Smart Mode", VerticalAlignment = VerticalAlignment.Center };
        _smartDot = new TextBlock { Text = "·", Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center };
        _smartDesc = new TextBlock { Text = _state.Settings.SmartOptions.Describe(), Opacity = 0.8, MaxWidth = 160, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new Icon(Icons.Bolt), _smartLabel, _smartDot, _smartDesc } };
        _smart.Content = sp;
        if (_top != null) FitSearch(_top.Bounds.Width);
    }

    /// <summary>Picks what Smart Mode downloads links as. False if the window was closed without saving.</summary>
    async Task<bool> PickSmartChoices()
    {
        var d = new OptionsDialog(null, _state.Settings.SmartOptions, "Smart Mode choices");
        if (await d.ShowDialog<bool?>(this) != true) return false;
        _state.Settings.SmartOptions = d.Result.Clone();
        return true;
    }

    async Task EditSmart()
    {
        if (!await PickSmartChoices()) return;
        ShowSmart();
        Changed();
    }

    async Task ToggleSmart()
    {
        if (_smart.IsChecked == true)
        {
            if (!await PickSmartChoices()) { _smart.IsChecked = false; return; }
            _state.Settings.SmartMode = true;
            ShowBanner($"Smart Mode is on: links download right away as {_state.Settings.SmartOptions.Describe()}.", "Change", () => _ = EditSmart());
        }
        else
        {
            _state.Settings.SmartMode = false;
            HideBanner();
        }
        ShowSmart();
        Changed();
    }

    async Task<bool> OpenSettings(int tab = SettingsDialog.TabGeneral)
    {
        var d = new SettingsDialog(_state.Settings, tab);
        var ok = await d.ShowDialog<bool?>(this) == true;
        await AfterSettings(d, ok);
        return ok;
    }

    async Task AfterSettings(SettingsDialog d, bool ok)
    {
        _ = RefreshFooter(); // the engine may have been installed or updated there
        if (ok)
        {
            App.ApplyTheme(_state.Settings.Theme);
            Changed();
            if (!StartAtLogin.Set(_state.Settings.StartAtLogin) && _state.Settings.StartAtLogin)
                await Dialog.Info(this, "Settings", "ClipHarbor couldn't set itself to start when you sign in. Your other settings were saved.");
        }
        Func<Task>? resume = null;
        bool wasWaiting = false;
        if (Engine.HasEngine && (_setupBanner || _waitingForEngine || _pendingEngineResume != null))
        {
            resume = _pendingEngineResume;
            wasWaiting = _waitingForEngine;
            if (_banner.IsVisible && _setupBanner) HideBanner();
            _setupBanner = _waitingForEngine = false;
            _pendingEngineResume = null;
        }
        if (!Engine.HasEngine && (!_banner.IsVisible || _setupBanner))
            ShowMissingEngineBanner(_pendingEngineResume);
        else if (resume == null && Engine.HasEngine && (!_banner.IsVisible || _setupBanner))
            _ = ShowDenoBannerIfNeededAsync();

        bool handledUpdate = d.UpdateRequested && d.FoundUpdate != null;
        if (handledUpdate)
        {
            _update = d.FoundUpdate;
            if (await UpdateNowAsync()) return;
        }
        if (resume != null && Engine.HasEngine) await resume();
        if ((resume != null || wasWaiting) && _incoming.Count > 0 && !_quitting && !_waitingForEngine && Engine.HasEngine)
            await EnsureIncomingDraining();

        if (!handledUpdate)
        {
            if (_readyProgram != null && d.FoundUpdate != null) ShowRestartBanner();
            else if (d.FoundUpdate != null) { _update = d.FoundUpdate; ShowUpdateBanner(); }
            else if (ok && d.LanguageChanged && Lang.Resolve(_state.Settings.Language) != Lang.Current)
                ShowLanguageRestartBanner();
        }
    }

    void ShowLanguageRestartBanner()
    {
        if (_readyProgram != null)
            ShowBanner("Restart ClipHarbor to use the new language.", "Restart now", () => RestartIntoUpdate(hidden: false));
        else if (Updater.CanRestartSelf)
            ShowBanner("Restart ClipHarbor to use the new language.", "Restart now", RestartApp);
        else
            ShowBanner("Restart ClipHarbor to use the new language.", null, null);
    }

    void RestartApp()
    {
        if (!Updater.CanRestartSelf || Platform.AppPath is not { Length: > 0 } program) return;
        _quitting = true;
        SingleInstance.StopListening();
        _updateCts?.Cancel();
        foreach (var c in _running.Values) c.Cancel();
        foreach (var it in _state.Items.Where(i => i.Status == ItemStatus.Downloading)) it.Status = ItemStatus.Queued;
        _state.Save();
        Updater.Launch(program, hidden: false, afterUpdate: false);
        Close();
        _shutdown();
    }

    // ---------------- row actions ----------------

    void OnRowAction(DownloadItem it, RowAction a)
    {
        switch (a)
        {
            case RowAction.Primary:
                if (it.Status is ItemStatus.Downloading or ItemStatus.Queued) Pause(it);
                else if (it.Status == ItemStatus.Done) OpenFile(it);
                else { it.Status = ItemStatus.Queued; it.Message = ""; }
                break;
            case RowAction.Folder: ShowInFolder(it); break;
            case RowAction.Remove: _ = Remove(new[] { it }, false); break;
            case RowAction.Fix: _ = FixInSettings(it); break;
            case RowAction.More: OpenRowMenu(it, _list.ActionSource); return;
            case RowAction.Details: _ = ShowMessage(it); return;
        }
        Changed();
    }

    /// <summary>"⋯" on a row: the same menu as a right-click, for that row (or for all selected rows, if it's one of them).</summary>
    void OpenRowMenu(DownloadItem it, Control? anchor)
    {
        if (!_list.Selected.Contains(it)) _list.List.SelectedItem = it;
        var m = BuildMenu();
        m.Placement = PlacementMode.BottomEdgeAlignedRight;
        m.Open(anchor ?? _list.List);
    }

    /// <summary>The whole message of a failed download, which the row has to cut short, with a way to copy it.</summary>
    async Task ShowMessage(DownloadItem it)
    {
        if (await Dialog.Ask(this, "Why it failed", it.Message, "Copy message", "Close"))
            try { await (Clipboard?.SetTextAsync(it.Message) ?? Task.CompletedTask); } catch { }
    }

    /// <summary>"Open Settings" on a failed download: after the settings are saved, it tries again.</summary>
    async Task FixInSettings(DownloadItem it)
    {
        bool engineHint = it.Message.Contains("engine", StringComparison.OrdinalIgnoreCase)
            || it.Message.Contains("converter", StringComparison.OrdinalIgnoreCase)
            || it.Message.Contains("ffmpeg", StringComparison.OrdinalIgnoreCase);
        int tab = engineHint ? SettingsDialog.TabEngineAbout : SettingsDialog.TabDownloading;
        if (!await OpenSettings(tab) || it.Status != ItemStatus.Failed) return;
        it.Status = ItemStatus.Queued; it.Message = "";
        Changed();
    }

    void Pause(DownloadItem it)
    {
        if (_running.TryGetValue(it.Id, out var c)) c.Cancel();
        it.Status = ItemStatus.Paused;
    }

    async Task Remove(IEnumerable<DownloadItem> items, bool deleteFiles)
    {
        var list = items.ToList();
        if (list.Count == 0) return;
        if (deleteFiles && !await Dialog.Ask(this, "Delete files", $"Delete {list.Count} file(s) from your computer?", "Delete", "Cancel")) return;
        var failed = new List<(DownloadItem item, string name, string why)>();
        foreach (var it in list)
        {
            bool running = _running.TryGetValue(it.Id, out var c);
            if (running) c!.Cancel();
            if (deleteFiles && File.Exists(it.FilePath))
            {
                try { File.Delete(it.FilePath); }
                catch (Exception ex)
                {
                    failed.Add((it, Path.GetFileName(it.FilePath), ex.Message));
                    continue;
                }
            }
            // A running download may still be writing there; its finish handler cleans up once it has stopped.
            if (!running) Engine.CleanupRedownloadStage(it);
            _state.Items.Remove(it);
        }
        Changed();
        if (failed.Count == 1)
        {
            var (item, name, why) = failed[0];
            ShowBanner($"Couldn't delete \"{name}\": {why}", "Try again", () => _ = Remove(new[] { item }.Where(i => _state.Items.Contains(i)), true), true);
        }
        else if (failed.Count > 1)
        {
            var names = string.Join(", ", failed.Take(3).Select(f => f.name)) + (failed.Count > 3 ? $" (+{failed.Count - 3} more)" : "");
            ShowBanner($"Couldn't delete {failed.Count} files ({names}). They may be open in another app.", "Details", async () =>
            {
                var detail = string.Join("\n\n", failed.Select(f => f.name + "\n" + f.why));
                if (await Dialog.Ask(this, "Files that couldn't be deleted", Lang.Keep(detail), "Try again", "Close"))
                    await Remove(failed.Select(f => f.item).Where(i => _state.Items.Contains(i)), true);
            }, true);
        }
    }

    void OpenFile(DownloadItem it)
    {
        if (File.Exists(it.FilePath)) Platform.Open(it.FilePath);
        else FileMissing(it, play: true);
    }

    void ShowInFolder(DownloadItem it)
    {
        if (File.Exists(it.FilePath)) { Platform.ShowInFolder(it.FilePath); return; }
        if (it.Status == ItemStatus.Done) { FileMissing(it, play: false); return; }
        var f = ItemFolder(it);
        if (Directory.Exists(f)) Platform.OpenFolder(f);
    }

    /// <summary>Drags finished downloads into another app: a Discord chat, a folder, a video editor. Only as a copy,
    /// so dropping them in a folder doesn't move them away from here.</summary>
    async Task DragOut(PointerEventArgs e, List<DownloadItem> items)
    {
        var data = new DataTransfer();
        foreach (var file in await FilesOf(items)) data.Add(DataTransferItem.CreateFile(file));
        if (data.Items.Count == 0) return;
        try { await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Copy); }
        catch { } // (the other app didn't take it: nothing changed here)
    }

    /// <summary>Copies finished downloads, to paste them into another app or a folder.</summary>
    async Task CopyFiles(List<DownloadItem> items)
    {
        var files = await FilesOf(items);
        if (files.Count == 0 || Clipboard == null) return;
        try
        {
            await Clipboard.SetFilesAsync(files);
            await Clipboard.FlushAsync(); // still there to paste after ClipHarbor is closed (Windows)
        }
        catch { }
    }

    /// <summary>The files of these downloads that are still where they were saved; says so if none are.</summary>
    async Task<List<IStorageItem>> FilesOf(List<DownloadItem> items)
    {
        var files = new List<IStorageItem>();
        foreach (var it in items)
            if (File.Exists(it.FilePath) && await StorageProvider.TryGetFileFromPathAsync(it.FilePath) is { } file) files.Add(file);
        if (files.Count == 0) FileMissing(items[0], play: false);
        return files;
    }

    static string ItemFolder(DownloadItem it)
    {
        var d = Path.GetDirectoryName(it.FilePath);
        if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) return d;
        var f = it.Options.Folder;
        if (it.Options.PlaylistSubfolder && it.Playlist.Length > 0) { var sub = Path.Combine(f, Engine.SafeName(it.Playlist)); if (Directory.Exists(sub)) f = sub; }
        return f;
    }

    /// <summary>The file was renamed, moved or deleted outside ClipHarbor: say so and offer to point to it.</summary>
    void FileMissing(DownloadItem it, bool play)
    {
        var name = string.IsNullOrEmpty(it.FilePath) ? it.Title : Path.GetFileName(it.FilePath);
        ShowBanner($"Can't find \"{name}\". It may have been renamed, moved or deleted.", "Find it…", () => _ = FindFile(it, play), true);
    }

    async Task FindFile(DownloadItem it, bool play)
    {
        IStorageFolder? start = null;
        try { var f = ItemFolder(it); if (Directory.Exists(f)) start = await StorageProvider.TryGetFolderFromPathAsync(f); } catch { }
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = Lang.T("Find {0}", it.Title), SuggestedStartLocation = start });
        var path = picked.FirstOrDefault()?.TryGetLocalPath();
        if (path == null || !File.Exists(path)) return;
        it.FilePath = path;
        it.TotalBytes = new FileInfo(path).Length;
        Changed();
        if (play) Platform.Open(path); else Platform.ShowInFolder(path);
    }

    ContextMenu BuildMenu()
    {
        var sel = _list.Selected.ToList();
        var m = new ContextMenu();
        void Add(string text, Action a) { var mi = new MenuItem { Header = text }; mi.Click += (_, _) => a(); m.Items.Add(mi); }
        void Sep() { if (m.Items.Count > 0 && m.Items[^1] is not Separator) m.Items.Add(new Separator()); }
        var one = sel.Count == 1 ? sel[0] : null;
        if (one?.Status == ItemStatus.Done) Add("Play", () => OpenFile(one));
        if (one != null) Add("Show in " + Platform.FileManagerName, () => ShowInFolder(one));
        var done = sel.Where(i => i.Status == ItemStatus.Done).ToList();
        if (done.Count > 0) Add(done.Count == 1 ? "Copy file" : "Copy files", () => _ = CopyFiles(done));
        if (one != null) Add("Copy link", () => { try { Clipboard?.SetTextAsync(one.Url); } catch { } });
        if (one != null) Add("Open page in browser", () => Platform.Open(one.Url));
        if (one?.Status == ItemStatus.Failed && one.Message.Length > 0) Add("Why it failed…", () => _ = ShowMessage(one));
        Sep();
        if (sel.Any(i => i.Status is ItemStatus.Downloading or ItemStatus.Queued))
            Add("Pause", () => { foreach (var i in sel) if (i.Status is ItemStatus.Downloading or ItemStatus.Queued) Pause(i); Changed(); });
        if (sel.Any(i => i.Status is ItemStatus.Paused or ItemStatus.Failed or ItemStatus.Canceled))
            Add("Resume / try again", () => { foreach (var i in sel) if (i.Status is ItemStatus.Paused or ItemStatus.Failed or ItemStatus.Canceled) { i.Status = ItemStatus.Queued; i.Message = ""; } Changed(); });
        if (sel.Any(i => i.Status == ItemStatus.Done))
            Add("Download again", () =>
            {
                foreach (var i in sel.Where(i => i.Status == ItemStatus.Done))
                {
                    if (!string.IsNullOrEmpty(i.FilePath)) i.RedownloadTarget = i.FilePath;
                    Engine.CleanupRedownloadStage(i);
                    i.PendingStageStem = ""; i.PendingStageOverwrite = false; i.PendingStageSignature = ""; i.PendingStageFiles.Clear();
                    i.Status = ItemStatus.Queued; i.FilePath = ""; i.Progress = 0; i.DoneBytes = 0; i.Message = ""; i.ResumeValidator = ""; i.HasSubtitles = null; i.ForceRedownload = true;
                }
                Changed();
            });
        if (one?.Status == ItemStatus.Done && IsVideoFile(one.FilePath))
        {
            Sep();
            Add("Make a GIF", () => MakeAnimation(one, "gif"));
            Add("Make an animated WebP", () => MakeAnimation(one, "webp"));
            var smaller = new MenuItem { Header = "Make smaller" };
            foreach (var (label, mb) in DownloadOptions.SizeLimits.Where(s => s.mb > 0))
            {
                var mi = new MenuItem { Header = "Under " + label };
                mi.Click += (_, _) => MakeSmaller(one, mb);
                smaller.Items.Add(mi);
            }
            m.Items.Add(smaller);
            Sep();
        }
        if (one != null && !one.Direct && one.SourceFile.Length == 0)
            Add("Change quality or format…", async () =>
            {
                var d = new OptionsDialog(null, one.Options, "Choices for this download");
                if (await d.ShowDialog<bool?>(this) == true)
                {
                    if (_running.TryGetValue(one.Id, out var c)) c.Cancel();
                    if (string.IsNullOrEmpty(one.RedownloadTarget) && !string.IsNullOrEmpty(one.FilePath)) one.RedownloadTarget = one.FilePath;
                    bool hadFile = !string.IsNullOrEmpty(one.RedownloadTarget);
                    Engine.CleanupRedownloadStage(one);
                    one.PendingStageStem = ""; one.PendingStageOverwrite = false; one.PendingStageSignature = ""; one.PendingStageFiles.Clear();
                    one.Options = d.Result.Clone(); one.Status = ItemStatus.Queued; one.Progress = 0; one.DoneBytes = 0; one.FilePath = ""; one.Message = ""; one.ResumeValidator = ""; one.HasSubtitles = null;
                    if (hadFile) one.ForceRedownload = true;
                    Changed();
                }
            });
        Sep();
        Add("Remove from list", () => _ = Remove(sel, false));
        if (sel.Any(i => File.Exists(i.FilePath))) Add("Remove and delete file", () => _ = Remove(sel, true));
        return m;
    }

    static readonly string[] VideoExt = { ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".avi", ".flv", ".ts", ".3gp", ".wmv" };

    /// <summary>The ending of the item's file, or of its link before it's downloaded.</summary>
    static string FileExt(DownloadItem i)
    {
        var p = i.FilePath.Length > 0 ? i.FilePath : i.Url;
        try { if (p.Contains("://")) p = new Uri(p).AbsolutePath; } catch { }
        return Path.GetExtension(p).ToLowerInvariant();
    }

    /// <summary>GIFs and animated WebPs: made by ClipHarbor, or downloaded straight from a .gif/.webp link.</summary>
    static bool IsAnimation(DownloadItem i) =>
        i.Options.Kind == MediaKind.Animation || (i.Direct && FileExt(i) is ".gif" or ".webp");

    static bool IsVideoFile(string path) => File.Exists(path) && VideoExt.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Adds a list entry that turns a finished video into a GIF or WebP next to it.</summary>
    async void MakeAnimation(DownloadItem src, string format)
    {
        if (!Engine.HasFfmpeg)
        {
            await Dialog.Info(this, "Make a " + format.ToUpperInvariant(), "This needs the free converter (ffmpeg). Open Settings → Download engine and press Install or Add converter first.");
            return;
        }
        var last = _state.Settings.LastOptions;
        _state.Items.Add(new DownloadItem
        {
            Url = src.Url, Title = src.Title, Uploader = src.Uploader, ThumbnailUrl = src.ThumbnailUrl, DurationSeconds = src.DurationSeconds,
            SourceFile = src.FilePath,
            Options = new DownloadOptions
            {
                Kind = MediaKind.Animation, Format = format, Folder = Path.GetDirectoryName(src.FilePath) ?? src.Options.Folder,
                AnimationWidth = last.Kind == MediaKind.Animation ? last.AnimationWidth : 480,
            },
        });
        if (_nav.SelectedKey is "failed" or "subs" or "audio" or "video") Navigate("all");
        Changed();
    }

    /// <summary>Adds a list entry that makes a smaller copy of a finished video, e.g. to fit Discord's 20 MB.</summary>
    async void MakeSmaller(DownloadItem src, int mb)
    {
        if (!Engine.HasFfmpeg)
        {
            await Dialog.Info(this, "Make smaller", "This needs the free converter (ffmpeg). Open Settings → Download engine and press Install or Add converter first.");
            return;
        }
        if (File.Exists(src.FilePath) && new FileInfo(src.FilePath).Length <= (long)mb * 1_000_000)
        {
            await Dialog.Info(this, "Make smaller", $"This video is already under {mb} MB ({Fmt.Bytes(new FileInfo(src.FilePath).Length)}).");
            return;
        }
        _state.Items.Add(new DownloadItem
        {
            Url = src.Url, Title = $"{src.Title} ({mb} MB)", Uploader = src.Uploader, ThumbnailUrl = src.ThumbnailUrl, DurationSeconds = src.DurationSeconds,
            SourceFile = src.FilePath,
            Options = new DownloadOptions { Kind = MediaKind.Video, Format = "mp4", TargetSizeMB = mb, Folder = Path.GetDirectoryName(src.FilePath) ?? src.Options.Folder },
        });
        if (_nav.SelectedKey is "failed" or "subs" or "audio" or "gifs") Navigate("all");
        Changed();
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        var cmd = Ui.CommandKey(this);
        if (!e.KeyModifiers.HasFlag(cmd)) return;
        if (e.Key == Key.V && FocusManager?.GetFocusedElement() is not TextBox) { _ = PasteFromClipboard(); e.Handled = true; }
        else if (e.Key == Key.F) { _search.Focus(); e.Handled = true; }
        else if (e.Key == Key.A && FocusManager?.GetFocusedElement() is not TextBox && _list.IsVisible) { _list.List.SelectAll(); e.Handled = true; }
    }

    // ---------------- scheduler ----------------

    public void Changed() { _dirty = true; _list.Rebuild(); UpdateCounts(); if (_subs.IsVisible) _subs.Rebuild(); }

    void Tick()
    {
        if (_quitting) return;
        int max = Math.Max(1, _state.Settings.MaxConcurrent);
        int running = _running.Count;
        foreach (var it in _state.Items.Where(i => i.Status == ItemStatus.Queued).OrderBy(i => i.Added).ToList())
        {
            if (running >= max || _shot != null || _engineUpdating) break;
            if (_state.MustWait(it, _running)) continue;
            Start(it);
            running++;
        }
        var active = _state.Items.Where(i => i.Status == ItemStatus.Downloading).ToList();
        double speed = active.Sum(i => i.Speed);
        int queued = _state.Items.Count(i => i.Status == ItemStatus.Queued);
        var parts = new List<string>();
        if (active.Count > 0) parts.Add($"{active.Count} downloading" + (speed > 0 ? $" at {Fmt.Bytes(speed)}/s" : ""));
        if (queued > 0) parts.Add($"{queued} waiting");
        if (parts.Count == 0) parts.Add(_state.Items.Count == 0 ? "Ready" : $"{_state.Items.Count(i => i.Status == ItemStatus.Done)} of {_state.Items.Count} downloaded");
        if (!Engine.HasEngine) parts.Add(Engine.MissingCustomEngine ? "custom engine not found (Settings)" : "engine not installed");
        else if (!Engine.HasFfmpeg) parts.Add("converter missing (Settings)");
        _status.Text = Lang.Join("   ·   ", parts);
        App.SetTrayText("ClipHarbor — " + parts[0]);
        if (active.Count > 0) RowView.RefreshAll();
        if (_dirty && _shot == null)
        {
            _dirty = false;
            AppState.StateSnapshot? snap = null;
            try { snap = _state.Snapshot(); } catch { _dirty = true; }
            if (snap is { } s) _ = Task.Run(() => AppState.Write(s));
        }
    }

    void Start(DownloadItem it)
    {
        var cts = new CancellationTokenSource();
        _running[it.Id] = cts;
        it.Status = ItemStatus.Downloading;
        it.Message = ""; it.Speed = 0; it.Eta = -1; it.Phase = "";
        Changed();
        _ = Task.Run(async () =>
        {
            string? error = null; bool canceled = false;
            try
            {
                await Engine.RunDownloadAsync(it, cts.Token, async p => await Dispatcher.UIThread.InvokeAsync(() => _state.IsOwnedByOther(it, p)));
                await Engine.RecordVideoSizeAsync(it);
            }
            catch (OperationCanceledException) { canceled = true; }
            catch (Exception ex) { if (cts.IsCancellationRequested) canceled = true; else error = ex.Message; }
            Dispatcher.UIThread.Post(() =>
            {
                // Only this run's entry (a newer run of the same item must stay tracked).
                if (_running.GetValueOrDefault(it.Id) == cts) _running.Remove(it.Id);
                if (!_state.Items.Contains(it))
                {
                    // Removed while downloading: now that it has stopped, its staging folder can go.
                    _ = Task.Run(() => Engine.CleanupRedownloadStage(it));
                    Changed();
                    return;
                }
                if (canceled) { if (it.Status == ItemStatus.Downloading) it.Status = ItemStatus.Paused; }
                else if (error != null) { it.Status = ItemStatus.Failed; it.Message = error; }
                else if (_state.TakeFreeNameIfShared(it)) { it.Speed = 0; it.Phase = ""; }
                else
                {
                    it.Status = ItemStatus.Done; it.Progress = 1; it.Speed = 0; it.Phase = "";
                    NotifyDone(it);
                }
                Changed();
            });
        });
    }

    void NotifyDone(DownloadItem it)
    {
        if (!_state.Settings.NotifyWhenDone || IsActive) return;
        if (_state.Items.Any(i => i.Status is ItemStatus.Downloading or ItemStatus.Queued)) return;
        Platform.Notify(Lang.T("Downloads finished"), it.Title, TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
    }

    async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_quitting || _shot != null) return;
        // Signing out or shutting down: never hold it up (that cancels the logout). Save and go.
        if (e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown) { EndForSessionEnd(); return; }
        e.Cancel = true;
        var s = _state.Settings;
        // No tray icon to come back from (the desktop refused it): hiding would leave no way back in.
        if (App.TrayFailed) { await QuitAsync(); return; }
        if (!s.BackgroundAsked)
        {
            // Ask once; the answer is kept and can be changed in Settings.
            s.BackgroundAsked = true;
            s.RunInBackground = await Dialog.Ask(this, "Keep ClipHarbor running?",
                $"ClipHarbor can keep running in the {TrayName} after you close this window, so it keeps checking your subscriptions and finishing downloads. " +
                $"Open it again from the icon in the {TrayName}.\n\nYou can change this later in Settings.",
                "Keep running", "Quit");
            Changed();
        }
        // The setting is followed as written: on means closing always goes to the tray.
        if (s.RunInBackground) { Hide(); return; }
        await QuitAsync();
    }

    // ---------------- screenshot mode ----------------

    /// <summary>Renders the window (and an optional dialog) to PNG files, then quits. Used by automated checks.</summary>
    async Task ScreenshotAsync()
    {
        Window? dialog = null;
        try
        {
            await Task.Delay(300);
            var preview = Environment.GetEnvironmentVariable("CLIPHARBOR_PREVIEW");
            if (preview != null) dialog = Preview(preview);
            await RefreshFooter(); // asking the engine for its version can take longer than the wait below
            await Task.Delay(1500);
            Save(this, _shot!);
            if (dialog != null) Save(dialog, Path.ChangeExtension(_shot!, ".dialog.png"));
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); Environment.ExitCode = 1; }
        dialog?.Close();
        _quitting = true;
        Close();
        _shutdown();
    }

    static void Save(Window w, string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // The window's own root (its background plus everything inside), placed at 0,0.
        var root = w.GetVisualChildren().OfType<Visual>().First();
        var size = w.ClientSize;
        var scale = w.RenderScaling;
        using var bmp = new RenderTargetBitmap(new PixelSize((int)(size.Width * scale), (int)(size.Height * scale)), new Vector(96 * scale, 96 * scale));
        bmp.Render(root);
        bmp.Save(path);
    }

    /// <summary>Developer preview (screenshot mode only): sample rows and dialogs.</summary>
    Window? Preview(string what)
    {
        _state.Settings.Theme = what.Contains("dark") ? "Dark" : "Light"; // screenshots don't follow this computer's setting
        App.ApplyTheme(_state.Settings.Theme);
        if (what.Contains("smart")) { _state.Settings.SmartMode = true; ShowSmart(); }
        // Pictures for publishing can show a neutral folder instead of the real user name.
        var folder = Environment.GetEnvironmentVariable("CLIPHARBOR_PREVIEW_FOLDER") is { Length: > 0 } pf ? pf : AppState.DefaultFolder();
        var o = new DownloadOptions { Folder = folder };
        var now = DateTime.Now;
        _state.Items.AddRange(new[]
        {
            new DownloadItem { Title = "Mountain trail timelapse — sunrise to sunset", Uploader = "Sample Channel", DurationSeconds = 754, Options = o.Clone(), Status = ItemStatus.Downloading, Progress = .42, Speed = 3.4e6, Eta = 38, TotalBytes = 214_000_000, Added = now },
            new DownloadItem { Title = "Lo-fi beats for studying (1 hour mix)", Uploader = "Another Creator", DurationSeconds = 3612, Options = new DownloadOptions { Kind = MediaKind.Audio, Format = "mp3" }, Status = ItemStatus.Queued, Added = now.AddMinutes(-1) },
            new DownloadItem { Title = "How to bake sourdough bread at home", Uploader = "Kitchen Notes", DurationSeconds = 1265, Options = new DownloadOptions { MaxHeight = 2160, Subtitles = true }, Status = ItemStatus.Done, TotalBytes = 1_480_000_000, Added = now.AddMinutes(-5), Playlist = "Weekend baking" },
            new DownloadItem { Title = "Episode 12: Building a tiny cabin", Uploader = "Workshop", DurationSeconds = 932, Options = new DownloadOptions { MaxHeight = 720 }, Status = ItemStatus.Paused, Progress = .63, TotalBytes = 98_000_000, Added = now.AddMinutes(-7) },
            new DownloadItem { Title = "Private video", Options = o.Clone(), Status = ItemStatus.Failed, Message = "YouTube only shares this video with people who are signed in. Turn on \"Use sign-in from browser\" in Settings and pick a browser where you're signed in to YouTube.", Added = now.AddMinutes(-9) },
        });
        HideBanner();
        Window? d = null;
        if (what.Contains("gif"))
        {
            _state.Items.Add(new DownloadItem { Title = "Cat discovers the cucumber", Uploader = "@funnyclips", DurationSeconds = 9, Options = new DownloadOptions { Kind = MediaKind.Animation, Format = "gif" }, Status = ItemStatus.Downloading, Phase = "converting", Progress = .55, Added = now.AddSeconds(1) });
            var info = new LinkInfo { Title = "Cat discovers the cucumber", Uploader = "@funnyclips", Duration = 9, Heights = new() { 720, 480, 360 } };
            d = new OptionsDialog(info, new DownloadOptions { Kind = MediaKind.Animation, Format = "gif", Folder = folder }, "Download");
        }
        Changed();
        if (d == null && what.Contains("options"))
        {
            var info = new LinkInfo { Title = "How to bake sourdough bread at home", Uploader = "Kitchen Notes", Duration = 1265, Heights = new() { 2160, 1440, 1080, 720, 480, 360 }, SizeByHeight = new() { [2160] = 1_400_000_000, [1080] = 310_000_000, [720] = 150_000_000 }, AudioSize = 20_000_000, SubtitleLangs = new() { "en", "es", "fr", "de" } };
            d = new OptionsDialog(info, o, "Download");
        }
        else if (what.Contains("nosubs"))
        {
            var info = new LinkInfo { Title = "Mountain trail timelapse — sunrise to sunset", Uploader = "Sample Channel", Duration = 754, Heights = new() { 1080, 720, 480 } };
            d = new OptionsDialog(info, o, "Download");
        }
        else if (what.Contains("playlist"))
        {
            var info = new LinkInfo { Title = "Weekend baking", Uploader = "Kitchen Notes", IsPlaylist = true };
            for (int i = 1; i <= 12; i++) info.Entries.Add(new PlaylistEntry { Title = $"Baking lesson {i}", Duration = 300 + i * 41, Url = "x" + i, Id = "x" + i });
            d = new OptionsDialog(info, o, "Download playlist");
        }
        else if (what.Contains("settings")) d = new SettingsDialog(_state.Settings, what.Contains("engine") ? SettingsDialog.TabEngineAbout : SettingsDialog.TabGeneral);
        else if (what.Contains("subs")) Navigate("subs");
        else if (what.Contains("gifs")) Navigate("gifs");
        if (d != null) { d.ShowActivated = false; d.Show(this); }
        return d;
    }
}
