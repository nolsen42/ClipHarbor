using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace ClipHarbor;

public enum RowAction { None, Primary, Folder, Remove, Fix, More, Details }

/// <summary>Scrollable list of downloads, with an empty-state message.</summary>
public class DownloadList : Panel
{
    public List<DownloadItem> Source = new();
    public Func<DownloadItem, bool> Filter = _ => true;
    public string Search = "";
    public event Action<DownloadItem, RowAction>? ActionClicked;
    public event Action<DownloadItem>? Opened;
    public event Action? MenuRequested;
    /// <summary>Hands finished downloads to another app when they're dragged there. Not set where that can't be done.</summary>
    public Func<PointerEventArgs, List<DownloadItem>, Task>? DragOut;
    DownloadItem? _pressed;
    Point _pressedAt;
    bool _pressedOneOfSeveral;

    readonly ObservableCollection<DownloadItem> _view = new();
    public readonly ListBox List = new() { SelectionMode = SelectionMode.Multiple };
    readonly StackPanel _empty = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Spacing = 10, Margin = new Thickness(40, 0, 40, 60) };
    readonly Icon _emptyIcon = new(Icons.Download, 40) { Classes = { "brand" }, Stroke = 1.6 };
    readonly TextBlock _emptyTitle = Ui.Text("", "title");
    readonly TextBlock _emptyHint = Ui.Text("", "sub");
    string _baseEmptyTitle = "";
    string _baseEmptyHint = "";
    Geometry _baseEmptyIcon = Icons.Download;
    string? _shownEmptyTitle;
    string? _shownEmptyHint;

    public string EmptyTitle { set { _baseEmptyTitle = value; UpdateEmpty(); } }
    public string EmptyHint { set { _baseEmptyHint = value; UpdateEmpty(); } }
    public Geometry EmptyIcon { set { _baseEmptyIcon = value; UpdateEmpty(); } }

    void UpdateEmpty()
    {
        bool searching = Search.Trim().Length > 0;
        var icon = searching ? Icons.Search : _baseEmptyIcon;
        var title = searching ? "No matching downloads" : _baseEmptyTitle;
        var hint = searching ? "Try a different search term or clear the search box." : _baseEmptyHint;
        if (!ReferenceEquals(_emptyIcon.Data, icon)) _emptyIcon.Data = icon;
        if (_shownEmptyTitle != title) { _shownEmptyTitle = title; _emptyTitle.Text = title; }
        if (_shownEmptyHint != hint) { _shownEmptyHint = hint; _emptyHint.Text = hint; }
        _emptyHint.IsVisible = hint.Length > 0;
    }

    public DownloadList()
    {
        List.Classes.Add("plain");
        List.ItemsSource = _view;
        List.Padding = new Thickness(12, 8, 12, 8);
        List.ItemTemplate = new FuncDataTemplate<DownloadItem>((_, _) => new RowView(this));
        List.DoubleTapped += (_, e) =>
        {
            if (e.Source is Visual v && v.FindAncestorOfType<Button>(true) != null) return;
            if (List.SelectedItem is DownloadItem it) Opened?.Invoke(it);
        };
        List.AddHandler(PointerPressedEvent, OnListPressed, RoutingStrategies.Tunnel);
        List.AddHandler(PointerMovedEvent, OnListMoved, RoutingStrategies.Tunnel);
        List.AddHandler(PointerReleasedEvent, OnListReleased, RoutingStrategies.Tunnel);
        List.ContextRequested += (_, e) => { if (List.SelectedItems?.Count > 0) { MenuRequested?.Invoke(); e.Handled = true; } };

        var circle = new Border
        {
            Classes = { "empty" }, Width = 96, Height = 96, CornerRadius = new CornerRadius(48), HorizontalAlignment = HorizontalAlignment.Center,
            Child = _emptyIcon,
            Margin = new Thickness(0, 0, 0, 8),
        };
        _emptyTitle.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyHint.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyHint.TextAlignment = TextAlignment.Center;
        _emptyHint.TextWrapping = TextWrapping.Wrap;
        _emptyHint.MaxWidth = 460;
        _empty.Children.AddRange(new Control[] { circle, _emptyTitle, _emptyHint });
        Children.Add(List);
        Children.Add(_empty);
    }

    void OnListPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        // (A finger scrolls the list, so only the mouse drags.)
        if (DragOut == null || e.Pointer.Type != PointerType.Mouse || e.GetCurrentPoint(List).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (e.Source is not Visual v || v.FindAncestorOfType<Button>(true) != null || v.FindAncestorOfType<ListBoxItem>(true)?.DataContext is not DownloadItem it) return;
        _pressed = it;
        _pressedAt = e.GetPosition(List);
        // Pressing one of several selected rows would select just that one, and they couldn't be dragged together.
        // So that waits until the button is released without dragging, as in a file manager.
        _pressedOneOfSeveral = e.KeyModifiers == KeyModifiers.None && List.SelectedItems is { Count: > 1 } all && all.Contains(it);
        if (_pressedOneOfSeveral) e.Handled = true;
    }

    void OnListMoved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } it) return;
        if (!e.GetCurrentPoint(List).Properties.IsLeftButtonPressed) { _pressed = null; return; }
        var moved = e.GetPosition(List) - _pressedAt;
        if (Math.Abs(moved.X) < 6 && Math.Abs(moved.Y) < 6) return; // a click with a shaky hand
        _pressed = null;
        if (it.Status != ItemStatus.Done) return;
        var selected = Selected.ToList();
        var dragged = selected.Contains(it) ? _view.Where(i => i.Status == ItemStatus.Done && selected.Contains(i)).ToList() : new List<DownloadItem> { it };
        _ = DragOut?.Invoke(e, dragged);
    }

    void OnListReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressed is { } it && _pressedOneOfSeveral && e.InitialPressMouseButton == MouseButton.Left) List.SelectedItem = it;
        _pressed = null;
    }

    public IEnumerable<DownloadItem> Selected => List.SelectedItems?.OfType<DownloadItem>().ToList() ?? new List<DownloadItem>();

    /// <summary>The button (or text) that raised the last action, so a menu can open next to it.</summary>
    public Control? ActionSource { get; private set; }

    internal void RaiseAction(DownloadItem it, RowAction a, Control? source = null)
    {
        ActionSource = source;
        ActionClicked?.Invoke(it, a);
    }

    /// <summary>Re-applies filter and search, keeping scroll position and selection where possible.</summary>
    public void Rebuild()
    {
        var q = Search.Trim();
        var next = Source.Where(Filter)
            .Where(i => q.Length == 0 || i.Title.Contains(q, StringComparison.OrdinalIgnoreCase) || i.Url.Contains(q, StringComparison.OrdinalIgnoreCase) || i.Uploader.Contains(q, StringComparison.OrdinalIgnoreCase) || i.Playlist.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.Added).ToList();

        var keep = new HashSet<DownloadItem>(next, ReferenceEqualityComparer.Instance);
        var autoScroll = List.AutoScrollToSelectedItem;
        List.AutoScrollToSelectedItem = false;
        try
        {
            // Remove gone items in place first so we don't bubble a selected/removed row down to the bottom via Move().
            for (int i = _view.Count - 1; i >= 0; i--)
                if (!keep.Contains(_view[i])) _view.RemoveAt(i);

            for (int i = 0; i < next.Count; i++)
            {
                if (i < _view.Count && ReferenceEquals(_view[i], next[i])) continue;
                int j = -1;
                for (int k = i + 1; k < _view.Count; k++) if (ReferenceEquals(_view[k], next[i])) { j = k; break; }
                if (j >= 0) _view.Move(j, i); else _view.Insert(i, next[i]);
            }
        }
        finally
        {
            List.AutoScrollToSelectedItem = autoScroll;
        }
        _empty.IsVisible = _view.Count == 0;
        if (_empty.IsVisible) UpdateEmpty();
        RowView.RefreshAll();
    }

    public static string Tooltip(DownloadItem it, RowAction a) => a switch
    {
        RowAction.Primary => it.Status switch
        {
            ItemStatus.Downloading or ItemStatus.Queued => "Pause",
            ItemStatus.Done => "Play",
            ItemStatus.Paused => "Resume",
            _ => "Try again",
        },
        RowAction.Folder => "Show in " + Platform.FileManagerName,
        RowAction.Remove => "Remove from list",
        RowAction.More => "More",
        _ => ""
    };

    /// <summary>Whether a failed download can be fixed in Settings (its message says so, e.g. "Turn on 'Use sign-in from browser' in Settings").</summary>
    public static bool FixInSettings(DownloadItem it) => it.Status == ItemStatus.Failed && it.Message.Contains("in Settings");
}

/// <summary>One download in the list. Refreshed in place while it runs.</summary>
public class RowView : Border
{
    static readonly HashSet<RowView> Live = new();
    public static void RefreshAll() { foreach (var r in Live.ToList()) r.Update(); }

    readonly DownloadList _owner;
    readonly Thumbs.View _thumb = new(110, 62);
    readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _meta = new() { Classes = { "sub", "small" }, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly ProgressBar _bar = new() { Classes = { "thin" }, Minimum = 0, Maximum = 1, Width = 280, VerticalAlignment = VerticalAlignment.Center };
    readonly Icon _statusIcon = new() { Width = 13, Height = 13, Stroke = 2 };
    readonly TextBlock _status = new() { Classes = { "small" }, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    readonly Button _primary = Ui.IconButton(Icons.Pause, "Pause");
    readonly Button _folder = Ui.IconButton(Icons.Folder, "Show in folder");
    readonly Button _remove = Ui.IconButton(Icons.Close, "Remove from list");
    /// <summary>The item's menu, the same one a right-click (desktop) or long-press (phone) opens.
    /// On the phone it's only on finished downloads, in place of ✕.</summary>
    readonly Button _more = Ui.IconButton(Icons.More, "More");
    readonly Button _fix = new() { Content = "Open Settings", Classes = { "link" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), IsVisible = false };
    /// <summary>When a finished download was added, shown where its buttons appear (desktop).</summary>
    readonly TextBlock _when = new() { Classes = { "sub", "small", "when" }, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), IsVisible = false };
    readonly Grid _statusRow = new() { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), Margin = new Thickness(0, 4, 0, 0) };
    DownloadItem? _item;

    /// <summary>Phone layout: smaller picture, a progress bar that fits the width, no folder button.</summary>
    public static bool Compact;

    public RowView(DownloadList owner)
    {
        _owner = owner;
        Classes.Add(Compact ? "card" : "listrow");
        if (Compact) Margin = new Thickness(0, 0, 0, 6);
        Padding = new Thickness(10, 7);
        Height = 78;
        if (Compact)
        {
            _thumb = new Thumbs.View(88, 50);
            _bar.Width = 90; _bar.MinWidth = 0; // (the theme's 200 minimum would push the status text away)
            _folder.IsVisible = false;
            // On a tablet (or a phone on its side) the row has room for the desktop's picture and progress bar.
            SizeChanged += (_, e) =>
            {
                bool roomy = e.NewSize.Width >= 560;
                _thumb.Width = roomy ? 110 : 88; _thumb.Height = roomy ? 62 : 50;
                _bar.Width = roomy ? 220 : 90;
            };
        }

        _statusRow.Children.Add(_bar);
        _statusIcon.Margin = new Thickness(0, 0, 6, 0);
        Grid.SetColumn(_statusIcon, 1);
        Grid.SetColumn(_status, 2);
        _statusRow.Children.Add(_statusIcon);
        _statusRow.Children.Add(_status);

        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 12, 0), Children = { _title, _meta, _statusRow } };
        foreach (var b in new[] { _primary, _folder, _remove, _more }) { b.Classes.Add("row"); ((Icon)b.Content!).Width = ((Icon)b.Content!).Height = 18; }
        ((Icon)_more.Content!).Stroke = 3.2; // dots, not hairlines
        _more.IsVisible = false;
        _remove.Classes.Add("danger");
        _remove.Margin = new Thickness(6, 0, 0, 0); // a little apart, so it's not hit instead of the folder
        var actions = new StackPanel { Classes = { "actions" }, Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { _fix, _primary, _folder, _more, _remove } };

        // A failed download's message is often longer than the row: click (or tap) it to read all of it.
        _status.Tapped += (_, e) =>
        {
            if (_item?.Status != ItemStatus.Failed || _item.Message.Length == 0) return;
            e.Handled = true;
            _owner.RaiseAction(_item, RowAction.Details, _status);
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        grid.Children.Add(_thumb);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        var right = new Panel { Children = { _when, actions } };
        Grid.SetColumn(right, 2); grid.Children.Add(right);
        Child = grid;

        _primary.Click += (_, _) => { if (_item != null) _owner.RaiseAction(_item, RowAction.Primary); };
        _folder.Click += (_, _) => { if (_item != null) _owner.RaiseAction(_item, RowAction.Folder); };
        _remove.Click += (_, _) => { if (_item != null) _owner.RaiseAction(_item, RowAction.Remove); };
        _fix.Click += (_, _) => { if (_item != null) _owner.RaiseAction(_item, RowAction.Fix); };
        _more.Click += (_, _) => { if (_item != null) _owner.RaiseAction(_item, RowAction.More, _more); };
        ToolTip.SetTip(_folder, DownloadList.Tooltip(new DownloadItem(), RowAction.Folder));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _item = DataContext as DownloadItem;
        Update();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e) { base.OnAttachedToVisualTree(e); Live.Add(this); Update(); }
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e) { base.OnDetachedFromVisualTree(e); Live.Remove(this); }

    static void SetClass(Control c, string cls) { foreach (var k in new[] { "good", "bad", "warn", "sub" }) c.Classes.Set(k, k == cls); }

    public void Update()
    {
        var it = _item;
        if (it == null) return;
        _thumb.Set(it.ThumbnailUrl, it.Options.Kind == MediaKind.Audio, it.DurationSeconds);
        Ui.SetTitle(_title, Lang.Keep(it.Title.Length > 0 ? it.Title : it.Url));

        var bits = new List<string> { it.Direct ? "File" : it.Describe() };
        if (it.IsClip) bits.Add($"Part {Fmt.Time(it.ClipStart)}–{Fmt.Time(it.ClipEnd)}");
        if (it.TotalBytes > 0) bits.Add(Fmt.Bytes(it.TotalBytes));
        bool showSubs = !it.Direct && it.Options.Kind == MediaKind.Video
            && (it.Status == ItemStatus.Done ? (it.HasSubtitles ?? it.Options.Subtitles) : it.Options.Subtitles);
        if (showSubs) bits.Add("Subtitles");
        if (it.Uploader.Length > 0) bits.Add(it.Uploader);
        if (it.Playlist.Length > 0) bits.Add("▸ " + it.Playlist);
        _meta.Text = Lang.Join("  ·  ", bits);

        bool running = it.Status == ItemStatus.Downloading;
        _bar.IsVisible = running;
        _statusIcon.IsVisible = !running;
        _status.Margin = new Thickness(running ? 10 : 0, 0, 0, 0);
        var audioFallback = it.Options.Kind == MediaKind.Animation ? AudioFallbackKind.None : it.AudioFallback;
        if (running)
        {
            bool finishing = it.Phase == "processing";
            _bar.Classes.Set("finishing", finishing);
            _bar.Value = finishing ? 1 : it.Progress;
            SetClass(_status, "");
            if (finishing) _status.Text = "Finishing up…";
            else if (it.Phase == "converting")
                _status.Text = $"Making {it.Options.Format.ToUpperInvariant()}" + (it.Progress > 0 ? $"  ·  {it.Progress * 100:0}%" : "…");
            else if (it.Phase == "shrinking")
                _status.Text = $"Fitting to {DownloadOptions.SizeText(it.Options.TargetSizeMB)}" + (it.Progress > 0 ? $"  ·  {it.Progress * 100:0}%" : "…");
            else
            {
                var parts = new List<string> { it.Progress > 0 ? $"{it.Progress * 100:0}%" : "Starting…" };
                if (it.Phase == "audio") parts.Add("audio");
                if (it.Speed > 0) parts.Add(Fmt.Bytes(it.Speed) + "/s");
                if (it.Eta > 0) parts.Add(Fmt.Duration(it.Eta) + " left");
                _status.Text = Lang.Join("  ·  ", parts);
            }
        }
        else
        {
            var (text, cls, icon) = it.Status switch
            {
                ItemStatus.Queued => ("Waiting in line", "sub", Icons.Clock),
                ItemStatus.Paused => ("Paused" + (it.Progress > 0 ? $" at {it.Progress * 100:0}%" : ""), "warn", Icons.Pause),
                ItemStatus.Done when audioFallback != AudioFallbackKind.None => (Lang.T("Downloaded  ·  {0}", Fmt.When(it.Added)) + "  ·  " + Lang.T("Public audio"), "warn", Icons.Alert),
                ItemStatus.Done => ("Downloaded  ·  " + Fmt.When(it.Added), "good", Icons.Check),
                ItemStatus.Canceled => ("Stopped", "sub", Icons.Close),
                _ => ("Failed: " + it.Message, "bad", Icons.Alert),
            };
            _status.Text = text;
            SetClass(_status, cls);
            SetClass(_statusIcon, cls);
            _statusIcon.Data = icon;
        }
        // Most of the list is finished downloads, so on the desktop they don't each say so: just the date. One that
        // needs a word (public audio instead of Premium) keeps its status line.
        bool quiet = !Compact && it.Status == ItemStatus.Done && audioFallback == AudioFallbackKind.None;
        Classes.Set("quiet", quiet);
        _statusRow.IsVisible = !quiet;
        _when.IsVisible = quiet;
        if (quiet) _when.Text = Fmt.When(it.Added);
        bool details = it.Status == ItemStatus.Failed && it.Message.Length > 0;
        var doneTip = it.Status == ItemStatus.Done ? audioFallback switch
        {
            AudioFallbackKind.MissingJsRuntime => Lang.T(Engine.MissingJsRuntimeNote(fatal: false)),
            AudioFallbackKind.CookieReadFailed => Lang.T("Couldn't read browser sign-in — using public audio."),
            AudioFallbackKind.PublicFormats => Lang.T("YouTube returned no usable signed-in formats — using public audio."),
            _ => null,
        } : null;
        ToolTip.SetTip(_status, details ? Lang.T(it.Message) + "\n\n" + Lang.T("Click to see the whole message and copy it.") : doneTip);
        _status.Cursor = details ? new Cursor(StandardCursorType.Hand) : null;
        _fix.IsVisible = !Compact && DownloadList.FixInSettings(it);
        // Desktop: "⋯" on every row, next to ✕. Phone: a finished download gets "⋯" (its menu has Remove from list) in place of ✕.
        _more.IsVisible = !Compact || it.Status == ItemStatus.Done;
        _remove.IsVisible = !Compact || !_more.IsVisible;

        ((Icon)_primary.Content!).Data = it.Status switch
        {
            ItemStatus.Downloading or ItemStatus.Queued => Icons.Pause,
            ItemStatus.Done or ItemStatus.Paused => Icons.Play,
            _ => Icons.Retry,
        };
        _primary.Classes.Set("brand", it.Status == ItemStatus.Done);
        ToolTip.SetTip(_primary, DownloadList.Tooltip(it, RowAction.Primary));
    }
}
