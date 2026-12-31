using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace ClipHarbor;

public class NavItem
{
    public string Key = "", Text = "";
    public Geometry? Glyph;
    /// <summary>Only shown while something is in it (or while it's the open one, so it never vanishes under the pointer).</summary>
    public bool WhenUsed;
    /// <summary>Something going on right now: sits below the others, so coming and going moves nothing, and shows how many.</summary>
    public bool Status;
    internal int Count;
    internal Border? View;
    internal TextBlock? CountText;
}

/// <summary>Left sidebar.</summary>
public class NavBar : Border
{
    public readonly List<NavItem> Items = new();
    public string SelectedKey = "all";
    public event Action<string>? Selected;
    readonly StackPanel _stack = new() { Margin = new Thickness(0, 14, 0, 0) };
    readonly StackPanel _statusStack = new() { Margin = new Thickness(0, 18, 0, 0) };
    readonly TextBlock _footerTop = new() { Classes = { "sub", "small" }, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _footerBottom = new() { Classes = { "sub", "small" }, TextTrimming = TextTrimming.CharacterEllipsis };
    /// <summary>The version lines at the bottom were clicked.</summary>
    public event Action? FooterClicked;

    public NavBar()
    {
        Classes.Add("sidebar");
        Width = 210;
        var dock = new DockPanel();
        var footer = new Border
        {
            Background = Brushes.Transparent, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
            Padding = new Thickness(20, 8, 8, 14),
            Child = new StackPanel { Spacing = 2, Children = { _footerTop, _footerBottom } },
        };
        ToolTip.SetTip(footer, "Settings");
        footer.PointerPressed += (_, _) => FooterClicked?.Invoke();
        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);
        dock.Children.Add(new ScrollViewer { Content = new StackPanel { Children = { _stack, _statusStack } }, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Child = dock;
    }

    public void SetFooter(string top, string bottom) { _footerTop.Text = top; _footerBottom.Text = bottom; }

    public void Build()
    {
        _stack.Children.Clear();
        _statusStack.Children.Clear();
        foreach (var it in Items)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            var icon = new Icon(it.Glyph!, 17) { Margin = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock { Text = it.Text, Classes = { "label" }, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            it.CountText = new TextBlock { Classes = { "sub", "small" }, Margin = new Thickness(6, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center, IsVisible = it.Status };
            Grid.SetColumn(label, 1); Grid.SetColumn(it.CountText, 2);
            grid.Children.AddRange(new Control[] { icon, label, it.CountText });
            var b = new Border { Classes = { "nav" }, Child = grid };
            var key = it.Key;
            b.PointerPressed += (_, _) => { SelectedKey = key; Refresh(); Selected?.Invoke(key); };
            it.View = b;
            (it.Status ? _statusStack : _stack).Children.Add(b);
        }
        Refresh();
    }

    public void SetCount(string key, int count)
    {
        var it = Items.FirstOrDefault(i => i.Key == key);
        if (it == null) return;
        it.Count = count;
        if (it.CountText != null) it.CountText.Text = count > 0 ? count.ToString() : "";
        ShowUsed(it);
    }

    void ShowUsed(NavItem it)
    {
        if (it.View != null) it.View.IsVisible = !(it.WhenUsed || it.Status) || it.Count > 0 || it.Key == SelectedKey;
    }

    public void Refresh()
    {
        foreach (var it in Items)
        {
            it.View?.Classes.Set("selected", it.Key == SelectedKey);
            ShowUsed(it);
        }
    }
}
