using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace ClipHarbor;

/// <summary>Follow channels or playlists; new videos download automatically.</summary>
public class SubscriptionsView : DockPanel
{
    readonly AppState _state;
    readonly MainWindow _main;
    readonly ListBox _list = new() { SelectionMode = SelectionMode.Multiple, Background = Brushes.Transparent };
    readonly TextBlock _empty = new() { Text = "No subscriptions yet. Press “Add subscription” and paste a channel or playlist link.", Classes = { "sub" }, Margin = new Thickness(16, 14), TextWrapping = TextWrapping.Wrap };
    readonly Button _add = Ui.Button("Add subscription", Icons.Plus, "accent");
    readonly Button _check = Ui.Button("Check now", Icons.Retry);
    readonly Button _toggle = Ui.Button("Pause", Icons.Pause);
    readonly Button _edit = Ui.Button("Choices…", Icons.Edit);
    readonly Button _remove = Ui.Button("Remove", Icons.Trash);
    const string Cols = "280,130,150,*";
    bool _checking;
    Subscription? _checkingSub;

    public SubscriptionsView(AppState state, MainWindow main)
    {
        _state = state; _main = main;
        Classes.Add("back");

        var hint = Ui.Text("Follow a channel or playlist and new videos are downloaded for you automatically.", "sub");
        hint.TextWrapping = TextWrapping.Wrap;
        var buttons = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, -8) };
        foreach (var b in new[] { _add, _check, _toggle, _edit, _remove })
        {
            b.Margin = new Thickness(0, 0, 8, 8);
            buttons.Children.Add(b);
        }
        var head = new StackPanel { Spacing = 4, Margin = new Thickness(20, 16, 20, 14), Children = { Ui.Text("Subscriptions", "title"), hint, buttons } };
        DockPanel.SetDock(head, Dock.Top);
        Children.Add(head);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions(Cols), Margin = new Thickness(10, 0), Height = 36 };
        string[] names = { "Name", "Saved as", "Last checked", "Status" };
        for (int i = 0; i < names.Length; i++) { var t = Ui.Text(names[i], "sub", "bold"); t.Margin = new Thickness(6, 0); Grid.SetColumn(t, i); header.Children.Add(t); }
        var headerBar = new Border { Classes = { "bar" }, BorderThickness = new Thickness(0, 0, 0, 1), Child = header, CornerRadius = new CornerRadius(8, 8, 0, 0) };

        _list.Classes.Add("table");
        _list.ItemTemplate = new FuncDataTemplate<Subscription>((_, _) =>
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions(Cols) };
            for (int i = 0; i < 4; i++)
            {
                var t = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0) };
                if (i == 0) t.FontWeight = FontWeight.SemiBold; else t.Classes.Add("sub");
                Grid.SetColumn(t, i);
                g.Children.Add(t);
            }
            g.DataContextChanged += (_, _) =>
            {
                if (g.DataContext is not Subscription s) return;
                ((TextBlock)g.Children[0]).Text = Lang.Keep(s.Name.Length > 0 ? s.Name : s.Url);
                ((TextBlock)g.Children[1]).Text = s.Options.Describe();
                ((TextBlock)g.Children[2]).Text = s.LastChecked == default ? "Never" : Fmt.When(s.LastChecked);
                var result = ReferenceEquals(_checkingSub, s) ? "Checking…" : s.LastResult;
                ((TextBlock)g.Children[3]).Text = s.Enabled
                    ? result
                    : result.Length > 0 ? Lang.Join(" · ", new[] { "Paused", result }) : "Paused";
                g.Opacity = s.Enabled ? 1 : 0.6;
            };
            return g;
        }, supportsRecycling: false);
        _list.DoubleTapped += async (_, _) => await EditChoices();
        _list.SelectionChanged += (_, _) => UpdateButtons();
        _list.ContextRequested += (_, e) =>
        {
            if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(true)?.DataContext is Subscription clicked
                && !(_list.SelectedItems?.Contains(clicked) ?? false))
            {
                _list.SelectedItems?.Clear();
                _list.SelectedItems?.Add(clicked);
            }
            if (_list.SelectedItems?.Count > 0) { BuildMenu().Open(_list); e.Handled = true; }
        };
        _list.KeyDown += (_, e) =>
        {
            if ((e.Key == Key.Delete || (Platform.IsMac && e.Key == Key.Back)) && _list.SelectedItems?.Count > 0)
            {
                _ = RemoveSelected();
                e.Handled = true;
            }
        };

        var table = new DockPanel();
        DockPanel.SetDock(headerBar, Dock.Top);
        table.Children.AddRange(new Control[] { headerBar, new Panel { Children = { _list, _empty } } });
        Children.Add(new Border { Classes = { "panel" }, Margin = new Thickness(20, 0, 20, 20), Child = table, ClipToBounds = true });

        _add.Click += async (_, _) => await AddSubscription();
        _check.Click += async (_, _) => await CheckAll(manual: true);
        _toggle.Click += (_, _) => ToggleSelected();
        _edit.Click += async (_, _) => await EditChoices();
        _remove.Click += (_, _) => _ = RemoveSelected();
        UpdateButtons();
    }

    public void Rebuild()
    {
        var sel = Selected.ToList();
        _list.ItemsSource = null;
        _list.ItemsSource = _state.Subscriptions.ToList();
        foreach (var s in sel) if (_state.Subscriptions.Contains(s)) _list.SelectedItems?.Add(s);
        _empty.IsVisible = _state.Subscriptions.Count == 0;
        UpdateButtons();
    }

    void UpdateButtons()
    {
        var sel = Selected.ToList();
        _check.IsEnabled = !_checking && _state.Subscriptions.Any(s => s.Enabled);
        _toggle.IsEnabled = sel.Count > 0;
        bool pauseAction = sel.Count == 0 || sel.Any(s => s.Enabled);
        _toggle.Content = Ui.Content(pauseAction ? "Pause" : "Resume", pauseAction ? Icons.Pause : Icons.Play);
        _edit.IsEnabled = sel.Count == 1;
        _remove.IsEnabled = sel.Count > 0;
    }

    ContextMenu BuildMenu()
    {
        var sel = Selected.ToList();
        var one = sel.Count == 1 ? sel[0] : null;
        var m = new ContextMenu();
        void Add(string text, Action a) { var mi = new MenuItem { Header = text }; mi.Click += (_, _) => a(); m.Items.Add(mi); }
        void Sep() { if (m.Items.Count > 0 && m.Items[^1] is not Separator) m.Items.Add(new Separator()); }

        if (!_checking && Engine.HasEngine)
            Add(one != null ? "Check this subscription" : "Check selected", () => _ = CheckSubscriptions(sel, manual: true, includePaused: true));
        if (one != null) Add("Choices…", () => _ = EditChoices());
        if (one != null) Add("Open page in browser", () => Platform.Open(one.Url));
        if (one != null) Add("Copy link", () => { try { _main.Clipboard?.SetTextAsync(one.Url); } catch { } });
        if (one != null && SubscriptionFolder(one) is { } folder && Directory.Exists(folder))
            Add("Open download folder", () => Platform.OpenFolder(folder));
        Sep();
        if (sel.Any(s => s.Enabled)) Add("Pause", () => SetEnabled(sel, false));
        if (sel.Any(s => !s.Enabled)) Add("Resume", () => SetEnabled(sel, true));
        Sep();
        Add("Remove", () => _ = RemoveSelected());
        return m;
    }

    static string SubscriptionFolder(Subscription s)
    {
        var f = string.IsNullOrWhiteSpace(s.Options.Folder) ? AppState.DefaultFolder() : s.Options.Folder;
        if (s.Options.PlaylistSubfolder && s.Name.Length > 0)
        {
            var sub = Path.Combine(f, Engine.SafeName(s.Name));
            if (Directory.Exists(sub)) return sub;
        }
        return f;
    }

    void ToggleSelected()
    {
        var sel = Selected.ToList();
        if (sel.Count == 0) return;
        SetEnabled(sel, enabled: !sel.Any(s => s.Enabled));
    }

    void SetEnabled(IEnumerable<Subscription> items, bool enabled)
    {
        bool any = false;
        foreach (var s in items)
        {
            if (s.Enabled == enabled) continue;
            s.Enabled = enabled;
            any = true;
        }
        if (!any) return;
        _main.Changed();
        Rebuild();
    }

    IEnumerable<Subscription> Selected => _list.SelectedItems?.OfType<Subscription>().ToList() ?? new List<Subscription>();

    async Task AddSubscription()
    {
        if (!Engine.HasEngine)
        {
            await Dialog.Info(_main, "Subscriptions", Engine.MissingCustomEngine
                ? "The custom download engine file wasn't found. Fix or clear its path in Settings."
                : "Subscriptions need the download engine. Open Settings and press Install engine first.");
            return;
        }
        string clip = "";
        try { if (_main.Clipboard != null) clip = await _main.Clipboard.TryGetTextAsync() ?? ""; } catch { }
        var p = new PromptDialog("Add subscription", "Link to a channel or playlist:", Engine.ExtractUrls(clip).FirstOrDefault() ?? "", "https://...");
        if (await p.ShowDialog<bool?>(_main) != true) return;
        var url = Engine.ExtractUrls(p.Value).FirstOrDefault() ?? p.Value.Trim();
        if (!Engine.IsUrl(url)) return;
        _add.IsEnabled = false; _add.Content = Ui.Content("Looking…", Icons.Plus);
        LinkInfo info;
        // A playlist is read whole (it gets new videos anywhere, usually at the end); a channel's newest 50 are enough.
        try { info = await Engine.AnalyzeAsync(url, CancellationToken.None, IsPlaylistLink(url) ? 0 : 50, forListing: true); }
        catch (Exception ex) { await Dialog.Info(_main, "Subscriptions", "Couldn't read that link: " + ex.Message); return; }
        finally { _add.IsEnabled = true; _add.Content = Ui.Content("Add subscription", Icons.Plus); }
        if (!info.IsPlaylist)
        {
            await Dialog.Info(_main, "Subscriptions", "That link is a single video. Use the link to the channel's videos page or a playlist.");
            return;
        }
        var d = new OptionsDialog(null, _state.Settings.LastOptions, "Subscribe to " + (info.Title.Length > 0 ? info.Title : "channel"));
        if (await d.ShowDialog<bool?>(_main) != true) return;
        var sub = new Subscription { Url = url, Name = info.Title.Length > 0 ? info.Title : url, Options = d.Result.Clone(), LastChecked = DateTime.Now, WholeListSeen = IsPlaylistLink(url), UncappedListSeen = IsPlaylistLink(url) };
        foreach (var e in info.Entries) sub.Seen.Add(e.Id);
        sub.LastResult = $"Following · {info.Entries.Count} existing videos skipped";
        _state.Subscriptions.Add(sub);
        int recent = Math.Min(5, info.Entries.Count);
        if (recent > 0)
        {
            var (picked, byDate) = PickInitialEntries(info.Entries, recent);
            var question = byDate
                ? $"Also download the newest {recent} videos now?"
                : $"Also download the first {recent} videos now?";
            if (await Dialog.Ask(_main, "Subscriptions", question))
                _main.Queue(info, sub.Options, picked, sub.Name);
        }
        _main.Changed();
        Rebuild();
    }

    async Task EditChoices()
    {
        var s = Selected.FirstOrDefault();
        if (s == null) return;
        var d = new OptionsDialog(null, s.Options, "Choices for " + s.Name);
        if (await d.ShowDialog<bool?>(_main) == true) { s.Options = d.Result.Clone(); _main.Changed(); Rebuild(); }
    }

    bool _askingRemove;

    async Task RemoveSelected()
    {
        var sel = Selected.ToList();
        if (sel.Count == 0 || _askingRemove) return;
        var question = sel.Count == 1
            ? $"Stop following “{sel[0].Name}”? Videos already downloaded stay where they are."
            : $"Stop following {sel.Count} subscriptions? Videos already downloaded stay where they are.";
        _askingRemove = true;
        try { if (!await Dialog.Ask(_main, "Remove subscription", question, "Remove", "Cancel")) return; }
        finally { _askingRemove = false; }
        sel = sel.Where(_state.Subscriptions.Contains).ToList();
        foreach (var s in sel) _state.Subscriptions.Remove(s);
        _main.Changed(); Rebuild();
    }

    public Task CheckNow() => CheckAll(manual: true);

    public async Task AutoCheck()
    {
        var hours = _state.Settings.SubscriptionCheckHours;
        if (hours <= 0 || !Engine.HasEngine) return;
        if (_state.Subscriptions.Any(s => s.Enabled && (DateTime.Now - s.LastChecked).TotalHours >= hours))
            await CheckAll(manual: false);
    }

    /// <summary>Picks up to <paramref name="count"/> initial videos when adding a subscription.
    /// Uses publish dates when every entry has one (so oldest-first playlists still get the newest videos);
    /// otherwise takes the first <paramref name="count"/> in list order and signals <c>byDate: false</c>.</summary>
    public static (List<PlaylistEntry> entries, bool byDate) PickInitialEntries(List<PlaylistEntry> all, int count)
    {
        if (count <= 0 || all.Count == 0) return (new(), false);
        if (all.All(e => e.PublishedUnix is > 0))
            return (all.Select((e, i) => (e, i))
                .OrderByDescending(x => x.e.PublishedUnix!.Value)
                .ThenBy(x => x.i)
                .Take(count)
                .Select(x => x.e)
                .ToList(), true);
        return (all.Take(count).ToList(), false);
    }

    /// <summary>A playlist link (YouTube's list=…) rather than a channel.</summary>
    static bool IsPlaylistLink(string url) =>
        url.Contains("list=", StringComparison.OrdinalIgnoreCase) || url.Contains("/playlist", StringComparison.OrdinalIgnoreCase);

    /// <summary>The videos added since the last check. Ones that turn out to be old (from before the subscription,
    /// never recorded) are remembered as seen without being returned.</summary>
    static async Task<(LinkInfo info, List<PlaylistEntry> fresh)> FindNewAsync(Subscription s)
    {
        bool Seen(PlaylistEntry e) => s.Seen.Contains(e.Id);
        void Remember(IEnumerable<PlaylistEntry> old) { foreach (var e in old) s.Seen.Add(e.Id); }

        if (IsPlaylistLink(s.Url))
        {
            // Playlists get new videos anywhere (usually at the end) and can be reordered, so read the full list (no --playlist-end cap).
            var all = await Engine.AnalyzeAsync(s.Url, CancellationToken.None, forListing: true);
            var unseen = all.Entries.Where(e => !Seen(e)).ToList();
            if (!s.WholeListSeen)
            {
                // Subscribed with an older version that only remembered the first 50: the rest isn't new.
                Remember(unseen);
                s.WholeListSeen = s.UncappedListSeen = true;
                return (all, new());
            }
            if (!s.UncappedListSeen)
            {
                // Older versions capped playlist checks at 2,000 entries: record any previously-invisible tail
                // beyond #2,000 once as seen without queueing it, while still catching new videos in the first 2,000.
                s.UncappedListSeen = true;
                if (all.Entries.Count > 2000)
                {
                    Remember(all.Entries.Skip(2000).Where(e => !Seen(e)));
                    unseen = all.Entries.Take(2000).Where(e => !Seen(e)).ToList();
                }
            }
            return (all, unseen);
        }

        int limit = 30;
        while (true)
        {
            var info = await Engine.AnalyzeAsync(s.Url, CancellationToken.None, limit, forListing: true);
            if (SplitChannel(info.Entries, s.Seen, ended: info.ListedCount < limit, lastTry: limit >= 1000) is { } split)
            {
                Remember(split.old);
                return (info, split.fresh);
            }
            limit = limit < 200 ? 200 : 1000; // every one new: read further back so none is missed
        }
    }

    /// <summary>Splits a channel's list (newest first) into new videos and old ones never recorded, or returns null
    /// when it doesn't reach back far enough to tell. New videos are the unseen ones above the first two seen ones
    /// in a row (one seen video alone at the top may be pinned); below that, everything is older.</summary>
    /// <param name="ended">The list is the channel's whole list.</param>
    /// <param name="lastTry">No more will be read: decide with what's there.</param>
    public static (List<PlaylistEntry> fresh, List<PlaylistEntry> old)? SplitChannel(IReadOnlyList<PlaylistEntry> list, ISet<string> seen, bool ended, bool lastTry)
    {
        bool Seen(int i) => seen.Contains(list[i].Id);
        int edge = -1;
        for (int i = 0; i < list.Count && edge < 0; i++)
            if (Seen(i) && (i + 1 < list.Count ? Seen(i + 1) : ended)) edge = i;

        if (edge >= 0 || ended || seen.Count == 0)
        {
            int stop = edge >= 0 ? edge : list.Count;
            return (list.Take(stop).Where(e => !seen.Contains(e.Id)).ToList(), list.Skip(stop).Where(e => !seen.Contains(e.Id)).ToList());
        }
        // A thousand new videos is far more than any channel uploads between checks: the videos seen before were
        // probably removed. Take these as the new starting point rather than downloading them all.
        if (lastTry) return (new(), list.Where(e => !seen.Contains(e.Id)).ToList());
        return null;
    }

    Task CheckAll(bool manual) => CheckSubscriptions(_state.Subscriptions.ToList(), manual, includePaused: false);

    async Task CheckSubscriptions(IReadOnlyList<Subscription> targets, bool manual, bool includePaused)
    {
        if (_checking || !Engine.HasEngine) return;
        _checking = true; UpdateButtons(); _check.Content = Ui.Content("Checking…", Icons.Retry);
        try
        {
            foreach (var s in targets)
            {
                if (!_state.Subscriptions.Contains(s) || (!includePaused && !s.Enabled)) continue;
                if (!manual && (DateTime.Now - s.LastChecked).TotalHours < _state.Settings.SubscriptionCheckHours) continue;
                _checkingSub = s; Rebuild();
                try
                {
                    var (info, fresh) = await FindNewAsync(s);
                    if (!_state.Subscriptions.Contains(s) || (!includePaused && !s.Enabled)) continue;
                    foreach (var e in fresh) s.Seen.Add(e.Id);
                    if (fresh.Count > 0) _main.Queue(info, s.Options, fresh, s.Name);
                    s.LastResult = fresh.Count == 1 ? "1 new video added" : fresh.Count > 0 ? $"{fresh.Count} new videos added" : "Up to date";
                }
                catch (Exception ex) { if (_state.Subscriptions.Contains(s) && (includePaused || s.Enabled)) s.LastResult = "Problem: " + ex.Message; }
                finally { _checkingSub = null; }
                if (_state.Subscriptions.Contains(s) && (includePaused || s.Enabled)) s.LastChecked = DateTime.Now;
                Rebuild();
            }
        }
        finally
        {
            _checking = false; _checkingSub = null; _check.Content = Ui.Content("Check now", Icons.Retry);
            Rebuild(); _main.Changed();
        }
    }
}
