using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ClipHarbor;

/// <summary>ClipHarbor's phone screen: a link box at the top, the downloads below, and a sheet with the
/// choices for a link. Links usually arrive from Android's Share menu.</summary>
public class PhoneView : Grid
{
    static PhoneView? _current;
    public static PhoneView Current => _current ??= new PhoneView();

    readonly AppState _state;
    readonly DownloadList _list = new();
    readonly TextBox _link = new() { Watermark = "Paste a video link", VerticalContentAlignment = VerticalAlignment.Center };
    readonly Border _banner = new() { Classes = { "banner" }, IsVisible = false, Padding = new Thickness(14, 10), Margin = new Thickness(12, 0, 12, 8), CornerRadius = new CornerRadius(8) };
    readonly TextBlock _bannerText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly Border _sheet = new() { IsVisible = false };
    readonly Dictionary<string, CancellationTokenSource> _running = new();
    CancellationTokenSource? _analyzeCts;
    bool _dirty;
    string? _busyText;
    DateTime _lastUpdate = DateTime.MinValue;

    PhoneView()
    {
        RowView.Compact = true;
        // Android often closes apps in the background: carry on with what was downloading.
        _state = AppState.Load(resumeInterrupted: true);
        Engine.Settings = _state.Settings;
        Bind(BackgroundProperty, this.GetResourceObservable("Back"));
        Avalonia.Controls.Documents.TextElement.SetFontSize(this, 15);

        // Header
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { new Logo { Width = 30, Height = 30 }, Ui.Text("ClipHarbor", "title") } };
        var listMenu = Ui.IconButton(Icons.More, "More");
        listMenu.Width = listMenu.Height = 40;
        ((Icon)listMenu.Content!).Stroke = 3.2; // dots, not hairlines
        listMenu.VerticalAlignment = VerticalAlignment.Center;
        listMenu.Click += (_, _) => ShowListMenu();
        var title = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(16, 14, 8, 10) };
        Grid.SetColumn(listMenu, 1);
        title.Children.AddRange(new Control[] { brand, listMenu });

        // Link box
        var paste = Ui.Button("Paste", Icons.Link);
        var go = Ui.Button("", Icons.Download, "accent");
        paste.Margin = new Thickness(8, 0, 0, 0); go.Margin = new Thickness(8, 0, 0, 0);
        paste.MinHeight = go.MinHeight = _link.MinHeight = 44;
        paste.Click += async (_, _) =>
        {
            var url = Engine.ExtractUrls(await ClipboardText()).FirstOrDefault();
            if (url == null) { Banner("That doesn't look like a link. Copy the address of a video and try again.", true); return; }
            _link.Text = url;
            await Analyze(url);
        };
        go.Click += async (_, _) => await Analyze(_link.Text ?? "");
        _link.KeyDown += async (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; await Analyze(_link.Text ?? ""); } };
        var input = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(12, 0, 12, 10) };
        Grid.SetColumn(paste, 1); Grid.SetColumn(go, 2);
        input.Children.AddRange(new Control[] { _link, paste, go });

        var bannerClose = Ui.IconButton(Icons.Close, "Close");
        bannerClose.Width = bannerClose.Height = 32;
        bannerClose.Margin = new Thickness(8, -4, -6, -4);
        bannerClose.VerticalAlignment = VerticalAlignment.Center;
        bannerClose.Click += (_, e) => { e.Handled = true; _banner.IsVisible = false; };
        var bannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        Grid.SetColumn(bannerClose, 1);
        bannerGrid.Children.AddRange(new Control[] { _bannerText, bannerClose });
        _banner.Child = bannerGrid;
        _banner.Tapped += (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<Button>(true) != null) return;
            var a = _bannerAction; _banner.IsVisible = false; a?.Invoke();
        };
        _bannerTimer.Tick += (_, _) => { _bannerTimer.Stop(); _banner.IsVisible = false; };

        // Downloads
        _list.Source = _state.Items;
        _list.EmptyTitle = "Nothing downloaded yet";
        _list.EmptyHint = ShareHint;
        _list.ActionClicked += OnAction;
        _list.Opened += it => { if (it.Status == ItemStatus.Done && File.Exists(it.FilePath)) Platform.Open(it.FilePath); };
        // Long-press (or a right-click) on a finished download.
        _list.MenuRequested += () => { if (_list.Selected.FirstOrDefault() is { } it) ShowItemMenu(it); };
        // A touch long-press is a "holding" gesture, not a context-menu request.
        _list.List.AddHandler(InputElement.HoldingEvent, (_, e) =>
        {
            if (e.HoldingState != HoldingState.Started) return;
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext is DownloadItem it) ShowItemMenu(it);
        }, handledEventsToo: true);
        _sheet.PointerPressed += (_, e) => { if (e.Source == _sheet) HideSheet(); };

        // Phone: the link box on top, the downloads under it. Tablet in landscape: the link box and the
        // choices for a link on the left, the downloads on the right (see Relayout).
        var top = new StackPanel { Children = { title, input, _banner } };
        var hintText = Ui.Text(ShareHint, "sub");
        hintText.TextWrapping = TextWrapping.Wrap;
        hintText.VerticalAlignment = VerticalAlignment.Top;
        _sideHint.Child = hintText;
        _side.Children.AddRange(new Control[] { _sideHint, _inline });
        Grid.SetRow(_side, 1);
        _dock.Children.AddRange(new Control[] { top, _side, _list });
        ArrangePanes();
        Children.Add(_dock);
        Children.Add(_sheet);

        _list.Rebuild();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) => Tick();
        timer.Start();
    }

    const string ShareHint = "In YouTube, X, Reddit or another app, press Share and pick ClipHarbor. Or paste a link above.";

    enum Fit { Phone, Roomy, TwoPane }
    Fit _fit = Fit.Phone;
    Thickness _safe;
    /// <summary>How much of this view the on-screen keyboard covers, and the height left for content.</summary>
    double _kb, _h;
    Avalonia.Controls.Platform.IInputPane? _keyboard;
    readonly Grid _dock = new() { RowDefinitions = new RowDefinitions("Auto,*") };
    /// <summary>Two-pane only: under the link box, the open link's choices, or a hint when there's none.</summary>
    readonly Panel _side = new();
    readonly Border _inline = new() { IsVisible = false };
    readonly Border _sideHint = new() { Classes = { "card" }, Margin = new Thickness(12, 4, 12, 0), Padding = new Thickness(16, 14), CornerRadius = new CornerRadius(12), VerticalAlignment = VerticalAlignment.Top };
    /// <summary>The choices for the link being looked at, while they're open (in the sheet, or beside the list).</summary>
    Border? _choices;
    ScrollViewer? _choicesScroll;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Relayout();
    }

    /// <summary>Fits the screen to its width: a phone uses all of it; a wider screen (a tablet, a phone on its
    /// side, a Chromebook) keeps the column readable and centered, with sheets as centered cards; a tablet in
    /// landscape shows the link box and choices beside the downloads.</summary>
    void Relayout()
    {
        double w = Bounds.Width - _safe.Left - _safe.Right, h = Bounds.Height - _safe.Top - _safe.Bottom;
        if (w <= 0 || h <= 0) return;
        _h = h;
        // The on-screen keyboard covers the bottom of the screen; the sheet (and the choices beside the list)
        // end above it. Only the part over this view counts: if the app was resized to end above the
        // keyboard, nothing is covered.
        _kb = 0;
        bool kbOpen = _keyboard?.State == Avalonia.Controls.Platform.InputPaneState.Open;
        if (kbOpen)
        {
            var r = _keyboard!.OccludedRect;
            _kb = Math.Max(0, Math.Min(r.Height, Bounds.Height - r.Top));
        }
        _sheet.Padding = new Thickness(_safe.Left, _safe.Top, _safe.Right, Math.Max(_safe.Bottom, _kb));
        // Typing in the link box or choices opens the keyboard, which can make the screen shorter
        // (the app is resized above it, so _kb can be 0). Leaving two panes then would jump the layout
        // or move the box being typed in, dropping focus and closing the keyboard.
        bool keepTwo = _fit == Fit.TwoPane && w >= 900 && (kbOpen || _link.IsFocused || FocusInChoices());
        var fit = w >= 900 && (h >= 560 || keepTwo) ? Fit.TwoPane : w >= 600 ? Fit.Roomy : Fit.Phone;
        double cap = fit == Fit.TwoPane ? 1400 : fit == Fit.Roomy ? 760 : w;
        double extra = Math.Max(0, Math.Floor((w - cap) / 2));
        // In two panes the choices are typed in beside the list, so they end above the keyboard (and scroll).
        double bottom = fit == Fit.TwoPane ? Math.Max(_safe.Bottom, _kb) : _safe.Bottom;
        _dock.Margin = new Thickness(_safe.Left + extra, _safe.Top, _safe.Right + extra, bottom);
        if (fit != _fit) { _fit = fit; ArrangePanes(); }
        PlaceChoices();
        if (_sheet.Child is Border card && card != _choices) FitSheetCard(card, 460);
    }

    bool FocusInChoices() =>
        _choices != null && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual v
        && (v == _choices || _choices.IsVisualAncestorOf(v));

    void ArrangePanes()
    {
        bool two = _fit == Fit.TwoPane;
        _dock.ColumnDefinitions = new ColumnDefinitions(two ? "400,*" : "*");
        Grid.SetRow(_list, two ? 0 : 1);
        Grid.SetRowSpan(_list, two ? 2 : 1);
        Grid.SetColumn(_list, two ? 1 : 0);
        _list.Margin = two ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        _side.IsVisible = two;
        // The hint sits on the left in two panes; saying it again in the empty list would be too much.
        _list.EmptyHint = two ? "" : ShareHint;
    }

    /// <summary>A sheet card: from the bottom edge on a phone, a centered card on a wider screen.</summary>
    void FitSheetCard(Border card, double maxWidth)
    {
        bool phone = _fit == Fit.Phone;
        card.CornerRadius = phone ? new CornerRadius(16, 16, 0, 0) : new CornerRadius(16);
        card.VerticalAlignment = phone ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        // Stretched up to a most width (and centered there), so it never overflows a screen just over 600 wide.
        card.HorizontalAlignment = HorizontalAlignment.Stretch;
        card.MaxWidth = phone ? double.PositiveInfinity : maxWidth;
        card.Width = double.NaN;
        // A phone on its side is short: keep the card's top and bottom gaps small there.
        card.Margin = phone ? new Thickness(0) : new Thickness(24, _h > 0 && _h < 520 ? 8 : 24);
    }

    /// <summary>Puts the open choices where they belong for the current layout: beside the list in two panes, otherwise in the sheet.</summary>
    void PlaceChoices()
    {
        var card = _choices;
        if (card == null)
        {
            _inline.Child = null;
            _inline.IsVisible = false;
            _sideHint.IsVisible = true;
            return;
        }
        if (_fit == Fit.TwoPane)
        {
            if (_sheet.Child == card) { _sheet.Child = null; _sheet.IsVisible = false; }
            if (_inline.Child != card) _inline.Child = card;
            card.CornerRadius = new CornerRadius(16);
            card.VerticalAlignment = VerticalAlignment.Top;
            card.HorizontalAlignment = HorizontalAlignment.Stretch;
            card.MaxWidth = double.PositiveInfinity;
            card.Width = double.NaN;
            card.Margin = new Thickness(12, 4, 12, 12);
            if (_choicesScroll != null) _choicesScroll.MaxHeight = double.PositiveInfinity;
            _inline.IsVisible = true;
            _sideHint.IsVisible = false;
        }
        else
        {
            if (_inline.Child == card) _inline.Child = null;
            _inline.IsVisible = false;
            _sideHint.IsVisible = true;
            // A menu opened beside the choices stays open (after turning the tablet); the choices
            // come into the sheet when it closes.
            if (_sheet.IsVisible && _sheet.Child is { } other && other != card) return;
            if (_choicesScroll != null) _choicesScroll.MaxHeight = 640;
            FitSheetCard(card, 560);
            if (_sheet.Child != card)
            {
                _sheet.Background = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0));
                _sheet.Child = card;
                _sheet.IsVisible = true;
            }
        }
    }

    void CloseChoices()
    {
        if (_choices != null && _sheet.Child == _choices) { _sheet.IsVisible = false; _sheet.Child = null; }
        _choices = null;
        _choicesScroll = null;
        PlaceChoices();
    }

    /// <summary>Closes the sheet (a tap outside it, Back); if it held the choices, they're closed too.</summary>
    void HideSheet()
    {
        _sheet.IsVisible = false;
        if (_choices != null && _sheet.Child == _choices) { CloseChoices(); return; }
        _sheet.Child = null;
        // Choices waiting behind the menu come back, unless the menu's button opened another menu.
        if (_choices != null) Dispatcher.UIThread.Post(PlaceChoices);
    }

    /// <summary>Shows a menu card in the sheet (closing the choices if they were there).</summary>
    void SetSheet(Border card, double maxWidth)
    {
        if (_choices != null && _sheet.Child == _choices) { _choices = null; _choicesScroll = null; PlaceChoices(); }
        FitSheetCard(card, maxWidth);
        _sheet.Background = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0));
        _sheet.Child = card;
        _sheet.IsVisible = true;
    }

    /// <summary>Android draws apps under the status bar and the navigation bar; keep the content clear of them.</summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        var top = TopLevel.GetTopLevel(this);
        if (top?.InsetsManager is not { } insets) return;
        var keyboard = _keyboard = top.InputPane;
        void Apply()
        {
            _safe = insets.SafeAreaPadding;
            Relayout();
        }
        // Back closes an open sheet (choices or the download's menu) before it leaves the app.
        top.BackRequested += (_, b) =>
        {
            if (_sheet.IsVisible) { HideSheet(); b.Handled = true; }
            else if (_choices != null) { CloseChoices(); b.Handled = true; }
        };
        insets.SafeAreaChanged += (_, _) => Apply();
        if (keyboard != null) keyboard.StateChanged += (_, _) => Apply();
        Apply();
    }

    // ---------------- links ----------------

    async Task<string> ClipboardText()
    {
        try { return (await TopLevel.GetTopLevel(this)!.Clipboard!.TryGetTextAsync())?.Trim() ?? ""; } catch { return ""; }
    }

    /// <summary>A link shared from another app.</summary>
    public void Shared(string text) => Dispatcher.UIThread.Post(async () =>
    {
        var url = Engine.ExtractUrls(text).FirstOrDefault();
        if (url != null) _link.Text = url;
        await Analyze(url ?? text);
    });

    /// <summary>The app came to the front: keep yt-dlp current, once a day.</summary>
    public void Resumed()
    {
        if (DateTime.Now - _lastUpdate < TimeSpan.FromHours(24)) return;
        _lastUpdate = DateTime.Now;
        _ = Task.Run(async () =>
        {
            var v = await AndroidSetup.Runner.UpdateAsync();
            if (v != null) Dispatcher.UIThread.Post(() => { if (!_banner.IsVisible) Banner($"The download engine was updated to {v}.", false); });
            // A newer ClipHarbor on GitHub: offer it (Android asks before installing).
            try
            {
                if (await Updater.CheckAsync(CancellationToken.None) is { AssetUrl.Length: > 0 } u)
                    Dispatcher.UIThread.Post(() => Banner($"ClipHarbor {u.Version.ToString(3)} is available. Tap to update.", false, () => _ = UpdateApp(u)));
            }
            catch { }
        });
    }

    async Task UpdateApp(UpdateInfo u)
    {
        var dir = Path.Combine(AndroidSetup.App.CacheDir!.AbsolutePath, "updates");
        Directory.CreateDirectory(dir);
        foreach (var old in Directory.EnumerateFiles(dir)) try { File.Delete(old); } catch { }
        var apk = Path.Combine(dir, "ClipHarbor.apk");
        var prog = new Progress<(string text, double frac)>(p => Banner(p.text + (p.frac > 0 && p.frac < 1 ? $"  ({p.frac * 100:0}%)" : ""), false, stay: true));
        try { await Updater.DownloadAsync(u, apk, prog, CancellationToken.None); }
        catch (Exception ex) { Banner("Couldn't download the update: " + ex.Message, true, () => _ = UpdateApp(u)); return; }
        if (AndroidSetup.InstallApk(apk)) _banner.IsVisible = false;
        else Banner("Allow ClipHarbor to install apps, then tap here to update.", false, () => AndroidSetup.InstallApk(apk));
    }

    Action? _bannerAction;
    readonly DispatcherTimer _bannerTimer = new();

    /// <summary>A message under the link box. Tapping it closes it, or runs <paramref name="onTap"/>; ✕ closes it.
    /// Plain messages go away by themselves after a while; ones with an action, or <paramref name="stay"/> (work in progress), wait.</summary>
    void Banner(string text, bool warn, Action? onTap = null, bool stay = false)
    {
        _bannerAction = onTap;
        _bannerText.Text = text;
        _banner.Classes.Set("warn", warn);
        _banner.IsVisible = true;
        _bannerTimer.Stop();
        if (onTap == null && !stay)
        {
            _bannerTimer.Interval = TimeSpan.FromSeconds(warn ? 12 : 6);
            _bannerTimer.Start();
        }
    }

    async Task Analyze(string text)
    {
        var url = Engine.ExtractUrls(text).FirstOrDefault() ?? "";
        if (url.Length == 0) { Banner("That doesn't look like a link. Copy the address of a video and try again.", true); return; }
        _analyzeCts?.Cancel();
        var cts = _analyzeCts = new CancellationTokenSource();
        Banner("Looking at the link…", false, stay: true);
        LinkInfo info;
        try { info = await Engine.AnalyzeAsync(url, cts.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { if (!cts.IsCancellationRequested) Banner("Couldn't read that link: " + ex.Message, true); return; }
        if (cts.IsCancellationRequested) return;
        _banner.IsVisible = false;
        _link.Text = "";
        ShowChoices(info);
    }

    // ---------------- the choices sheet ----------------

    void ShowChoices(LinkInfo info)
    {
        var o = _state.Settings.LastOptions.Clone();
        // A playlist isn't offered as GIFs (the choice is hidden), so the usual GIF choice falls back to video.
        if (info.IsPlaylist && o.Kind == MediaKind.Animation) o.Kind = MediaKind.Video;
        // A direct file link is saved as it is (as on the desktop), so it isn't offered as audio.
        if (info.IsDirectFile && o.Kind == MediaKind.Audio) o.Kind = MediaKind.Video;
        var video = new RadioButton { Content = info.IsDirectFile ? "Keep as is" : "Video", GroupName = "kind", IsChecked = o.Kind == MediaKind.Video };
        var audio = new RadioButton { Content = "Audio", GroupName = "kind", IsChecked = o.Kind == MediaKind.Audio, IsVisible = !info.IsDirectFile };
        var gif = new RadioButton { Content = "GIF", GroupName = "kind", IsChecked = o.Kind == MediaKind.Animation, IsVisible = !info.IsPlaylist };
        var quality = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var heights = new List<int> { 0 };
        var labels = new List<string> { "Best available" };
        foreach (var h in (info.Heights.Count > 0 ? info.Heights : new List<int> { 2160, 1440, 1080, 720, 480, 360 })
                     .Select(h => h >= 2160 ? 2160 : h >= 1440 ? 1440 : h >= 1080 ? 1080 : h >= 720 ? 720 : h >= 480 ? 480 : h >= 360 ? 360 : 240).Distinct().OrderByDescending(h => h))
        {
            heights.Add(h);
            var size = info.SizeByHeight.Where(kv => kv.Key <= h).OrderByDescending(kv => kv.Key).Select(kv => kv.Value).FirstOrDefault();
            labels.Add(DownloadOptions.QualityLabel(h) + (size > 0 ? "   ~" + Fmt.Bytes(size + info.AudioSize) : ""));
        }
        quality.ItemsSource = labels;
        var sel = heights.IndexOf(o.MaxHeight);
        // Not offered for this video: the best one that isn't above the usual choice.
        if (sel < 0 && o.MaxHeight > 0) sel = heights.FindIndex(v => v > 0 && v <= o.MaxHeight);
        quality.SelectedIndex = Math.Max(0, sel < 0 ? heights.IndexOf(1080) : sel);
        int shownFirst = quality.SelectedIndex;
        var audioFormat = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = new[] { "MP3", "M4A", "OPUS" } };
        var audioText = !info.IsDirectFile ? info.AvailableAudioText() : "";
        var sourceAudio = Ui.Text(audioText, "sub", "small");
        sourceAudio.TextWrapping = TextWrapping.Wrap;
        if (info.AudioFallback != AudioFallbackKind.None) sourceAudio.Classes.Add("warn");
        audioFormat.SelectedIndex = Math.Max(0, Array.IndexOf(new[] { "mp3", "m4a", "opus" }, o.Format));
        // GIF / animated WebP
        (string label, int width)[] gifSizes = { ("Small · 320 px", 320), ("Medium · 480 px", 480), ("Large · 720 px", 720) };
        var gifSize = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = gifSizes.Select(s => s.label).ToList() };
        gifSize.SelectedIndex = Math.Max(0, Array.FindIndex(gifSizes, s => s.width == o.AnimationWidth) is var gi && gi >= 0 ? gi : 1);
        var webp = new CheckBox { Content = "Animated WebP instead (smaller)", IsChecked = o.Kind == MediaKind.Animation && o.Format == "webp" };
        // Size limit: re-encode the finished video to fit, e.g. for Discord.
        var limit = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = DownloadOptions.SizeLimits.Select(s => s.mb == 0 ? "No size limit" : "Fit in " + s.label).ToList() };
        limit.SelectedIndex = Math.Max(0, Array.FindIndex(DownloadOptions.SizeLimits, s => s.mb == o.TargetSizeMB));
        var sizeNote = new TextBlock { Classes = { "sub", "small" }, Margin = new Thickness(0, -8, 0, 0), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        // Part of the video
        bool canClip = !info.IsPlaylist && !info.IsDirectFile && info.Duration > 0;
        var clip = new CheckBox { Content = "Only part:", VerticalAlignment = VerticalAlignment.Center };
        var from = new TextBox { Text = "0:00", Width = 86, VerticalContentAlignment = VerticalAlignment.Center };
        var to = new TextBox { Text = Fmt.Time(info.Duration), Width = 86, VerticalContentAlignment = VerticalAlignment.Center };
        var clipNote = new TextBlock { Classes = { "sub", "small" }, Margin = new Thickness(0, -8, 0, 0), TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var clipRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = canClip, Children = { clip, from, Ui.Text("to", "sub"), to } };

        double EffectiveClipDuration()
        {
            if (!canClip || clip.IsChecked != true) return 0;
            double s = Engine.ParseTime(from.Text), e = Engine.ParseTime(to.Text);
            if (s < 0 || e < 0 || e > info.Duration + 1) return 0;
            double len = Math.Min(e, info.Duration) - s;
            return len >= 0.5 ? len : 0;
        }

        void UpdateSizeNote()
        {
            int mb = limit.IsVisible ? DownloadOptions.SizeLimits[Math.Max(0, limit.SelectedIndex)].mb : 0;
            int h = quality.SelectedIndex >= 0 && quality.SelectedIndex < heights.Count ? heights[quality.SelectedIndex] : 0;
            var (note, warn) = Engine.SizeLimitNote(mb, info, h, EffectiveClipDuration());
            sizeNote.Text = note;
            sizeNote.Classes.Set("warn", warn);
            sizeNote.Classes.Set("sub", !warn);
            sizeNote.IsVisible = note.Length > 0;
        }

        void ShowClipError(string message)
        {
            clipNote.Text = message;
            clipNote.Classes.Set("bad", true);
            clipNote.Classes.Set("sub", false);
            clipNote.IsVisible = true;
        }

        void UpdateClipNote()
        {
            if (!canClip || clip.IsChecked != true)
            {
                clipNote.IsVisible = false;
                clipNote.Classes.Set("bad", false);
                clipNote.Classes.Set("sub", true);
                UpdateSizeNote();
                return;
            }
            double s = Engine.ParseTime(from.Text), e = Engine.ParseTime(to.Text);
            if (s >= 0 && e >= 0 && e <= info.Duration + 1 && Math.Min(e, info.Duration) - s >= 0.5)
            {
                clipNote.Text = Lang.T("Clip length: {0}", Fmt.ClipLength(Math.Min(e, info.Duration) - s));
                clipNote.Classes.Set("bad", false);
                clipNote.Classes.Set("sub", true);
                clipNote.IsVisible = true;
            }
            else
            {
                clipNote.IsVisible = false;
                clipNote.Classes.Set("bad", false);
                clipNote.Classes.Set("sub", true);
            }
            UpdateSizeNote();
        }

        from.TextChanged += (_, _) => { if (from.IsFocused) clip.IsChecked = true; UpdateClipNote(); };
        to.TextChanged += (_, _) => { if (to.IsFocused) clip.IsChecked = true; UpdateClipNote(); };
        clip.IsCheckedChanged += (_, _) => UpdateClipNote();
        limit.SelectionChanged += (_, _) => UpdateSizeNote();
        quality.SelectionChanged += (_, _) => UpdateSizeNote();

        void KindChanged()
        {
            // A direct file is saved as it is: no quality to pick, nothing to make smaller.
            quality.IsVisible = limit.IsVisible = video.IsChecked == true && !info.IsDirectFile;
            audioFormat.IsVisible = audio.IsChecked == true;
            sourceAudio.IsVisible = gif.IsChecked != true && audioText.Length > 0;
            gifSize.IsVisible = webp.IsVisible = gif.IsChecked == true;
            UpdateSizeNote();
        }
        video.IsCheckedChanged += (_, _) => KindChanged();
        audio.IsCheckedChanged += (_, _) => KindChanged();
        gif.IsCheckedChanged += (_, _) => KindChanged();
        KindChanged();

        var thumb = new Thumbs.View(120, 68);
        thumb.Set(info.Thumbnail, false, info.Duration);
        var sub = info.IsPlaylist ? $"Playlist · {info.Entries.Count} videos" : Lang.Join("  ·  ", new[] { info.Uploader, Fmt.Duration(info.Duration) }.Where(s => s.Length > 0));
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), Children =
        {
            Ui.Title(Lang.Keep(info.Title), new TextBlock { Classes = { "bold" }, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis }),
            Ui.Text(sub, "sub", "small"),
        } };
        Grid.SetColumn(text, 1);
        head.Children.AddRange(new Control[] { thumb, text });

        var cancel = Ui.Button("Cancel");
        var okLabel = info.IsPlaylist
            ? (info.Entries.Count == 1 ? "Download 1 video" : $"Download {info.Entries.Count} videos")
            : "Download";
        var ok = Ui.Button(okLabel, Icons.Download, "accent");
        cancel.HorizontalAlignment = ok.HorizontalAlignment = HorizontalAlignment.Stretch;
        cancel.HorizontalContentAlignment = ok.HorizontalContentAlignment = HorizontalAlignment.Center;
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Margin = new Thickness(0, 6, 0, 0) };
        Grid.SetColumn(ok, 1);
        cancel.Margin = new Thickness(0, 0, 5, 0); ok.Margin = new Thickness(5, 0, 0, 0);
        cancel.MinHeight = ok.MinHeight = 46;
        cancel.VerticalContentAlignment = ok.VerticalContentAlignment = VerticalAlignment.Center;
        buttons.Children.AddRange(new Control[] { cancel, ok });

        var scroll = new ScrollViewer { MaxHeight = 640 };
        var card = new Border
        {
            Classes = { "card", "sheet" }, Padding = new Thickness(18, 18, 18, 22),
            Child = scroll,
        };
        scroll.Content = new StackPanel { Spacing = 14, Children =
            {
                head,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 20, Children = { video, audio, gif } },
                quality, audioFormat, sourceAudio, gifSize, webp, limit, sizeNote, clipRow, clipNote,
                Ui.Text("Saved in Download/ClipHarbor", "sub", "small"),
                buttons,
            } };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("Surface"));
        if (_choices != null) CloseChoices(); // a newer link replaces the one that was open
        if (_sheet.IsVisible) _sheet.IsVisible = false; // (a menu that was open)
        _choices = card;
        _choicesScroll = scroll;
        PlaceChoices();
        cancel.Click += (_, _) => { if (_choices == card) CloseChoices(); };
        ok.Click += (_, _) =>
        {
            // Part of the video: checked first, so a typo doesn't close the sheet.
            double cs = -1, ce = -1;
            if (canClip && clip.IsChecked == true)
            {
                double s = Engine.ParseTime(from.Text), e = Engine.ParseTime(to.Text);
                if (s < 0 || e < 0) { ShowClipError("Type the times like 90, 1:30 or 1:02:03."); return; }
                if (e > info.Duration + 1) { ShowClipError($"The video is only {Fmt.Time(info.Duration)} long."); return; }
                e = Math.Min(e, info.Duration);
                if (e - s < 0.5) { ShowClipError("The end of the part has to come after the start."); return; }
                if (s > 0.5 || e < info.Duration - 0.5) { cs = s; ce = e; }
            }
            o.Kind = audio.IsChecked == true ? MediaKind.Audio : gif.IsChecked == true ? MediaKind.Animation : MediaKind.Video;
            if (o.Kind == MediaKind.Video) { o.Format = "mp4"; o.TargetSizeMB = DownloadOptions.SizeLimits[Math.Max(0, limit.SelectedIndex)].mb; }
            else if (o.Kind == MediaKind.Audio) o.Format = new[] { "mp3", "m4a", "opus" }[Math.Max(0, audioFormat.SelectedIndex)];
            else { o.Format = webp.IsChecked == true ? "webp" : "gif"; o.AnimationWidth = gifSizes[Math.Max(0, gifSize.SelectedIndex)].width; }
            o.Folder = AppState.DefaultFolder();
            var download = o.Clone();
            if (info.IsDirectFile && o.Kind == MediaKind.Video) download.TargetSizeMB = 0; // (the usual limit stays for next time)
            if (o.Kind == MediaKind.Video)
            {
                download.MaxHeight = heights[Math.Max(0, quality.SelectedIndex)];
                // Only a quality picked by hand becomes the new usual one; a video that simply
                // doesn't offer the usual quality shouldn't lower it for the next one.
                if (quality.SelectedIndex != shownFirst) o.MaxHeight = download.MaxHeight;
            }
            _state.Settings.LastOptions = o.Clone();
            Queue(info, download, cs, ce);
            if (_choices == card) CloseChoices();
        };
    }

    void Queue(LinkInfo info, DownloadOptions o, double clipStart = -1, double clipEnd = -1)
    {
        bool part = clipStart >= 0 && clipEnd > clipStart;
        if (info.IsPlaylist)
        {
            var t = DateTime.Now; int k = 0;
            foreach (var e in info.Entries)
                _state.Items.Add(new DownloadItem
                {
                    Url = e.Url, Title = e.Title, Uploader = e.Uploader.Length > 0 ? e.Uploader : info.Uploader, ThumbnailUrl = e.Thumbnail,
                    DurationSeconds = e.Duration, Playlist = info.Title, Options = o.Clone(), Added = t.AddMilliseconds(-(k++)),
                });
        }
        else
            _state.Items.Add(new DownloadItem
            {
                Url = info.Url, Title = info.Title, Uploader = info.Uploader, ThumbnailUrl = info.Thumbnail,
                DurationSeconds = part ? clipEnd - clipStart : info.Duration, ClipStart = part ? clipStart : -1, ClipEnd = part ? clipEnd : -1,
                // A part gets its own name, so it never replaces (or is skipped as) the whole video.
                FileName = part ? Engine.ClipFileName(info.Title, clipStart, clipEnd) : "",
                Options = o.Clone(), Direct = info.IsDirectFile, TotalBytes = info.DirectSize,
            });
        Changed();
    }

    // ---------------- long-press menu for a finished download ----------------

    /// <summary>Share, make a GIF, make it smaller for Discord, or delete it. If the file was deleted elsewhere
    /// (Gallery, Files), only removing it from the list is left, so the row doesn't stay forever.</summary>
    void ShowItemMenu(DownloadItem it)
    {
        if (it.Status != ItemStatus.Done) return;
        if (!File.Exists(it.FilePath))
        {
            ShowMenu(Lang.Keep(it.Title), new List<(string, Geometry, Action)> { ("Remove from list", Icons.Close, () => { _state.Items.Remove(it); Changed(); }) });
            return;
        }
        bool isVideo = new[] { ".mp4", ".mkv", ".webm", ".mov", ".m4v" }.Contains(Path.GetExtension(it.FilePath).ToLowerInvariant());
        var items = new List<(string, Geometry, Action)> { ("Share", Icons.Link, () => AndroidSetup.Share(it.FilePath)) };
        if (isVideo)
        {
            items.Add(("Make a GIF", Icons.Image, () => AddConversion(it, new DownloadOptions { Kind = MediaKind.Animation, Format = "gif", AnimationWidth = 480 }, it.Title)));
            items.Add(("Make smaller for Discord…", Icons.Video, () => ShowSizeMenu(it)));
        }
        items.Add(("Remove from list", Icons.Close, () => { _state.Items.Remove(it); Changed(); }));
        items.Add(("Delete the file…", Icons.Trash, () => ShowMenu("Delete this file from your phone?", new List<(string, Geometry, Action)>
        {
            ("Delete", Icons.Trash, () =>
            {
                if (File.Exists(it.FilePath))
                {
                    try { File.Delete(it.FilePath); }
                    catch (Exception ex)
                    {
                        Banner($"Couldn't delete \"{Path.GetFileName(it.FilePath)}\": {ex.Message}", true);
                        return;
                    }
                }
                if (_running.TryGetValue(it.Id, out var c)) c.Cancel();
                else Engine.CleanupRedownloadStage(it);
                _state.Items.Remove(it);
                Changed();
            }),
            ("Cancel", Icons.Close, () => { }),
        }, Lang.Keep(Path.GetFileName(it.FilePath) + "\n\n" + Lang.T("This can't be undone.")))));
        ShowMenu(Lang.Keep(it.Title), items);
    }

    /// <summary>A failed download's whole message (the row cuts it short), with Try again, Copy and Remove.</summary>
    void ShowFailure(DownloadItem it)
    {
        ShowMenu(Lang.Keep(it.Title), new List<(string, Geometry, Action)>
        {
            ("Try again", Icons.Retry, () => { it.Status = ItemStatus.Queued; it.Message = ""; Changed(); }),
            ("Copy message", Icons.Link, () =>
            {
                try { _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(it.Message); Banner("Copied.", false); } catch { }
            }),
            ("Remove from list", Icons.Close, () => { _state.Items.Remove(it); Changed(); }),
        }, it.Message);
    }

    /// <summary>The header's "⋯": things for the whole list.</summary>
    void ShowListMenu()
    {
        int done = _state.Items.Count(i => i.Status is ItemStatus.Done or ItemStatus.Canceled);
        var items = new List<(string, Geometry, Action)>();
        if (done > 0)
            items.Add((Lang.T("Clear finished ({0})", done), Icons.Check, () =>
            {
                _state.Items.RemoveAll(i => i.Status is ItemStatus.Done or ItemStatus.Canceled);
                Changed();
                Banner("Cleared from the list. The files are still in Download/ClipHarbor.", false);
            }));
        if (items.Count == 0) { Banner("Nothing finished to clear yet.", false); return; }
        ShowMenu("Downloads", items);
    }

    /// <summary>The sizes Discord allows (the same list as the desktop app), leaving out the ones the video already fits in.</summary>
    void ShowSizeMenu(DownloadItem it)
    {
        long size = File.Exists(it.FilePath) ? new FileInfo(it.FilePath).Length : 0;
        var items = DownloadOptions.SizeLimits.Where(s => s.mb > 0 && size > (long)s.mb * 1_000_000)
            .Select(s => (s.label, (Geometry)Icons.Video, (Action)(() =>
                AddConversion(it, new DownloadOptions { Kind = MediaKind.Video, Format = "mp4", TargetSizeMB = s.mb }, $"{it.Title} ({DownloadOptions.SizeText(s.mb)})"))))
            .ToList();
        if (items.Count == 0) { Banner($"This video is already under {DownloadOptions.SizeText(DownloadOptions.SizeLimits[1].mb)}, so it fits on Discord as it is.", false); return; }
        ShowMenu("Make smaller for Discord", items);
    }

    /// <summary>A sheet of full-width buttons from the bottom of the screen, under a title
    /// (pass a video title through Lang.Keep so it isn't translated).</summary>
    void ShowMenu(string title, IEnumerable<(string text, Geometry icon, Action act)> items, string? detail = null)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Ui.Title(title,new TextBlock { Classes = { "bold" }, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(4, 0, 4, detail == null ? 8 : 2) }));
        if (detail != null)
            panel.Children.Add(new ScrollViewer
            {
                MaxHeight = 220, Margin = new Thickness(4, 0, 4, 10),
                Content = new TextBlock { Text = detail, TextWrapping = TextWrapping.Wrap, Classes = { "sub" } },
            });
        foreach (var (text, icon, act) in items)
        {
            var b = Ui.Button(text, icon);
            b.HorizontalAlignment = HorizontalAlignment.Stretch; b.HorizontalContentAlignment = HorizontalAlignment.Left; b.MinHeight = 48;
            b.Click += (_, _) => { HideSheet(); act(); };
            panel.Children.Add(b);
        }
        // Scrolls when the screen is too short for all the buttons (a phone on its side).
        var card = new Border { Padding = new Thickness(14, 18, 14, 22), Child = new ScrollViewer { Content = panel } };
        card.Bind(Border.BackgroundProperty, card.GetResourceObservable("Surface"));
        SetSheet(card, 460);
    }

    /// <summary>A new list entry that converts a finished download (GIF, or a smaller copy).</summary>
    void AddConversion(DownloadItem src, DownloadOptions o, string title)
    {
        o.Folder = Path.GetDirectoryName(src.FilePath) ?? AppState.DefaultFolder();
        _state.Items.Add(new DownloadItem
        {
            Url = src.Url, Title = title, Uploader = src.Uploader, ThumbnailUrl = src.ThumbnailUrl, DurationSeconds = src.DurationSeconds,
            SourceFile = src.FilePath, Options = o,
        });
        Changed();
    }

    // ---------------- downloads ----------------

    void OnAction(DownloadItem it, RowAction a)
    {
        if (a == RowAction.More) { ShowItemMenu(it); return; }
        if (a == RowAction.Details) { ShowFailure(it); return; }
        if (a == RowAction.Remove)
        {
            // A running download may still be writing to its staging folder; Start's finish handler cleans it once stopped.
            if (_running.TryGetValue(it.Id, out var c)) c.Cancel();
            else Engine.CleanupRedownloadStage(it);
            _state.Items.Remove(it);
        }
        else if (a == RowAction.Primary)
        {
            if (it.Status is ItemStatus.Downloading or ItemStatus.Queued)
            {
                if (_running.TryGetValue(it.Id, out var c)) c.Cancel();
                it.Status = ItemStatus.Paused;
            }
            else if (it.Status == ItemStatus.Done) { if (File.Exists(it.FilePath)) Platform.Open(it.FilePath); else Banner("That file isn't in Download/ClipHarbor anymore.", true); }
            else { it.Status = ItemStatus.Queued; it.Message = ""; }
        }
        Changed();
    }

    void Changed() { _dirty = true; _list.Rebuild(); }

    void Tick()
    {
        int max = Math.Clamp(_state.Settings.MaxConcurrent, 1, 3);
        foreach (var it in _state.Items.Where(i => i.Status == ItemStatus.Queued).OrderBy(i => i.Added).ToList())
        {
            if (_running.Count >= max) break;
            if (_state.MustWait(it, _running)) continue;
            Start(it);
        }
        if (_running.Count > 0) RowView.RefreshAll();
        // While anything runs, a foreground service keeps the app alive in the background.
        var busy = _running.Count == 0 ? null
            : _running.Count == 1 ? Lang.T("Downloading {0}", _state.Items.FirstOrDefault(i => i.Status == ItemStatus.Downloading)?.Title ?? "")
            : Lang.T("Downloading {0} items", _running.Count);
        if (busy != _busyText) { _busyText = busy; DownloadService.Update(AndroidSetup.App, busy); }
        if (_dirty)
        {
            _dirty = false;
            try { var snap = _state.Snapshot(); _ = Task.Run(() => AppState.Write(snap)); } catch { _dirty = true; }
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
            try { await Engine.RunDownloadAsync(it, cts.Token, async p => await Dispatcher.UIThread.InvokeAsync(() => _state.IsOwnedByOther(it, p))); }
            catch (OperationCanceledException) { canceled = true; }
            catch (Exception ex) { if (cts.IsCancellationRequested) canceled = true; else error = ex.Message; }
            Dispatcher.UIThread.Post(() =>
            {
                if (_running.GetValueOrDefault(it.Id) == cts) _running.Remove(it.Id);
                if (!_state.Items.Contains(it))
                {
                    _ = Task.Run(() => Engine.CleanupRedownloadStage(it));
                    Changed();
                    return;
                }
                if (canceled) { if (it.Status == ItemStatus.Downloading) it.Status = ItemStatus.Paused; }
                else if (error != null)
                {
                    it.Status = ItemStatus.Failed; it.Message = error;
                    Android.Util.Log.Warn("ClipHarbor", "Download failed: " + error); // readable with "adb logcat -s ClipHarbor"
                }
                else if (_state.TakeFreeNameIfShared(it)) { it.Speed = 0; it.Phase = ""; }
                else
                {
                    it.Status = ItemStatus.Done; it.Progress = 1; it.Speed = 0; it.Phase = "";
                    if (File.Exists(it.FilePath)) AndroidSetup.Scan(it.FilePath);
                    if (_state.Settings.NotifyWhenDone && !_state.Items.Any(i => i.Status is ItemStatus.Downloading or ItemStatus.Queued))
                        Platform.Notify(Lang.T("Downloads finished"), it.Title, IntPtr.Zero);
                }
                Changed();
            });
        });
    }
}
