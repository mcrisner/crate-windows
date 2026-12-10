using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Color = Windows.UI.Color;

namespace CrateUI;

/// Colors from DESIGN.md. Brushes are shared; switching light and dark only changes their color.
static class Theme
{
    static readonly List<(SolidColorBrush Brush, Color Light, Color Dark)> all = [];
    public static bool Dark { get; private set; }

    static Color C(uint v) => Color.FromArgb((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
    static SolidColorBrush B(uint light, uint dark) { var b = new SolidColorBrush(C(light)); all.Add((b, C(light), C(dark))); return b; }

    public static readonly SolidColorBrush Accent = B(0xFF0088FF, 0xFF0091FF), Green = B(0xFF34C759, 0xFF30D158), Orange = B(0xFFFF8D28, 0xFFFF9230), Red = B(0xFFFF383C, 0xFFFF4245),
        Primary = B(0xE4000000, 0xFFFFFFFF), Secondary = B(0x9E000000, 0xC5FFFFFF), Tertiary = B(0x72000000, 0x87FFFFFF), Quaternary = B(0x12000000, 0x18FFFFFF),
        Card = B(0xB3FFFFFF, 0x0DFFFFFF), Stroke = B(0x0F000000, 0x19FFFFFF), Divider = B(0x14000000, 0x15FFFFFF), AltRow = B(0x08000000, 0x08FFFFFF),
        OrangeBar = B(0x1FFF8D28, 0x1FFF9230), AltHover = B(0x0A000000, 0x0FFFFFFF), Field = B(0x0A000000, 0x0FFFFFFF), AccentSoft = B(0x2E0088FF, 0x2E0091FF),
        Spotify = B(0xFF1CBA54, 0xFF1CBA54), SoundCloud = B(0xFFFF6B00, 0xFFFF6B00), Apple = B(0xFFFA425C, 0xFFFA425C), YouTube = B(0xFFE61A1A, 0xFFE61A1A), Bandcamp = B(0xFF1C99B0, 0xFF1C99B0);
    public static readonly SolidColorBrush White = new(Colors.White), Clear = new(Colors.Transparent);

    static readonly Dictionary<SolidColorBrush, SolidColorBrush> soft = [];
    /// The tint at 13%, for pill backgrounds.
    public static SolidColorBrush Soft(SolidColorBrush b)
    {
        if (soft.TryGetValue(b, out var s)) return s;
        s = new SolidColorBrush(b.Color) { Opacity = 0.13 };
        soft[b] = s;
        return s;
    }

    public static void Apply(bool dark)
    {
        Dark = dark;
        foreach (var (b, l, d) in all) b.Color = dark ? d : l;
        foreach (var (b, s) in soft) s.Color = b.Color;
    }

    public static SolidColorBrush Tint(SourceKind s) => s switch { SourceKind.spotify => Spotify, SourceKind.soundcloud => SoundCloud, SourceKind.appleMusic => Apple, SourceKind.youtube => YouTube, _ => Bandcamp };
    public static SolidColorBrush Tint(Stage s) => s switch
    {
        Stage.ready => Green, Stage.needsAttention or Stage.needsDecision => Orange, Stage.alreadyInLibrary or Stage.cancelled or Stage.queued => Secondary, _ => Accent,
    };
}

/// Segoe Fluent glyphs standing in for the Mac's symbols.
static class G
{
    public const string Search = "", Download = "", Up = "", Warning = "", Clock = "", History = "", Folder = "", List = "", Link = "",
        Paste = "", X = "", Check = "", Pause = "", Dots = "", Cloud = "", Note = "", Play = "", Wave = "", Contact = "", More = "",
        Right = "", Hourglass = "", Stack = "", Sync = "", Copy = "", Question = "", Offline = "", Back = "", Info = "", Filter = "";

    public static string Of(SourceKind s) => s switch { SourceKind.spotify => Wave, SourceKind.soundcloud => Cloud, SourceKind.youtube => Play, _ => Note };
}

/// Small builders for the pieces every screen shares.
static class W
{
    public static TextBlock Text(string? s, double size = 13, SolidColorBrush? color = null, bool medium = false, bool bold = false, int lines = 1, bool digits = false, bool select = false)
    {
        var t = new TextBlock { Text = s ?? "", FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        if (color != null) t.Foreground = color;
        t.FontWeight = bold ? FontWeights.SemiBold : medium ? FontWeights.Medium : FontWeights.Normal;
        if (lines == 1) t.TextWrapping = TextWrapping.NoWrap;
        else { t.TextWrapping = TextWrapping.Wrap; if (lines > 0) t.MaxLines = lines; }
        if (digits) Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(t, FontNumeralAlignment.Tabular);
        t.IsTextSelectionEnabled = select;
        return t;
    }
    public static TextBlock Wrap(string? s, double size = 13, SolidColorBrush? color = null, bool bold = false) => Text(s, size, color, bold: bold, lines: 0);

    public static FontIcon Icon(string glyph, double size = 14, Brush? color = null)
    {
        var i = new FontIcon { Glyph = glyph, FontSize = size };
        if (color != null) i.Foreground = color;
        return i;
    }

    public static T Help<T>(this T e, string? text) where T : DependencyObject { ToolTipService.SetToolTip(e, string.IsNullOrEmpty(text) ? null : text); return e; }
    public static T Name<T>(this T e, string text) where T : DependencyObject { AutomationProperties.SetName(e, text); return e; }
    public static T At<T>(this T e, int col = 0, int row = 0) where T : FrameworkElement { Grid.SetColumn(e, col); Grid.SetRow(e, row); return e; }
    public static T Pad<T>(this T e, double l, double t, double r, double b) where T : FrameworkElement { e.Margin = new Thickness(l, t, r, b); return e; }
    public static T Show<T>(this T e, bool on) where T : UIElement { e.Visibility = on ? Visibility.Visible : Visibility.Collapsed; return e; }

    public static StackPanel Row(double gap, params UIElement?[] kids) => Stack(Orientation.Horizontal, gap, kids);
    public static StackPanel Col(double gap, params UIElement?[] kids) => Stack(Orientation.Vertical, gap, kids);
    static StackPanel Stack(Orientation o, double gap, UIElement?[] kids)
    {
        var s = new StackPanel { Orientation = o, Spacing = gap };
        foreach (var k in kids) if (k != null) s.Children.Add(k);
        return s;
    }

    /// Columns or rows from a spec like "auto,*,120".
    public static Grid Grid_(string? cols = null, string? rows = null, double colGap = 0, double rowGap = 0, params UIElement?[] kids)
    {
        var g = new Grid { ColumnSpacing = colGap, RowSpacing = rowGap };
        foreach (var c in cols?.Split(',') ?? []) g.ColumnDefinitions.Add(new ColumnDefinition { Width = Len(c) });
        foreach (var r in rows?.Split(',') ?? []) g.RowDefinitions.Add(new RowDefinition { Height = Len(r) });
        foreach (var k in kids) if (k != null) g.Children.Add(k);
        return g;
    }
    static GridLength Len(string s) => s == "auto" ? GridLength.Auto : s == "*" ? new GridLength(1, GridUnitType.Star) : new GridLength(double.Parse(s, System.Globalization.CultureInfo.InvariantCulture));

    /// size: 0 regular, 1 small.
    public static Button Button(object content, Action click, bool accent = false, bool small = false, string? help = null)
    {
        var b = new Button { Content = content, FontSize = small ? 12 : 13, MinHeight = 0, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        b.Padding = small ? new Thickness(9, 2, 9, 3) : new Thickness(12, 4, 12, 5);
        if (accent) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        b.Click += (_, _) => click();
        b.Help(help);
        return b;
    }
    /// Icon and text, with the same space on both sides of the icon.
    public static Button Labeled(string glyph, string text, Action click, bool accent = false, string? help = null)
    {
        var b = Button(Row(10, Icon(glyph), Text(text)), click, accent, help: help).Name(text);
        b.Padding = new Thickness(10, 4, 12, 5);
        return b;
    }

    /// A bare icon button.
    public static Button IconButton(string glyph, string help, Action click, double size = 14, Brush? color = null)
    {
        var b = new Button { Content = Icon(glyph, size, color), Background = Theme.Clear, BorderThickness = new Thickness(0), Padding = new Thickness(5), MinWidth = 0, MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
        b.Click += (_, _) => click();
        return b.Help(help).Name(help);
    }

    public static MenuFlyoutItem Item(string text, Action click, bool enabled = true)
    {
        var i = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        i.Click += (_, _) => click();
        return i;
    }
    public static MenuFlyout Menu(params MenuFlyoutItemBase?[] items)
    {
        var m = new MenuFlyout();
        foreach (var i in items) if (i != null) m.Items.Add(i);
        return m;
    }
    public static Button MoreButton(Func<MenuFlyout> menu)
    {
        Button? b = null;
        b = IconButton(G.More, "More", () => menu().ShowAt(b));
        return b;
    }

    public static Border Pill(string text, string? glyph = null, SolidColorBrush? tint = null, string? help = null)
    {
        var c = tint ?? Theme.Secondary;
        return new Border
        {
            CornerRadius = new CornerRadius(11), Padding = new Thickness(8, 2, 8, 3), Background = Theme.Soft(c), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Child = Row(4, glyph == null ? null : Icon(glyph, 10, c), Text(text, 11, c, medium: true, digits: true)),
        }.Help(help);
    }

    /// The rounded card at the top of a page. Every page uses the same margins.
    public static Border Panel(UIElement child, bool compact = false) => new()
    {
        CornerRadius = new CornerRadius(compact ? 14 : 18), Padding = compact ? new Thickness(16, 8, 12, 8) : new Thickness(16, 10, 10, 10), Margin = new Thickness(16, 8, 16, 8), Background = Theme.Card, BorderBrush = Theme.Stroke, BorderThickness = new Thickness(1), Child = child,
    };

    /// A titled box, like the Mac's GroupBox.
    public static StackPanel Group(string title, UIElement child, Thickness? padding = null) => Col(8, Text(title, 13, bold: true).Pad(2, 0, 0, 0), new Border
    {
        CornerRadius = new CornerRadius(8), Padding = padding ?? new Thickness(12), Background = Theme.Card, BorderBrush = Theme.Stroke, BorderThickness = new Thickness(1), Child = child,
    });

    /// A square checkbox with nothing beside it, so it centers exactly.
    public static ToggleButton Check(bool on, Action<bool> changed, string name)
    {
        var t = new ToggleButton
        {
            IsChecked = on, Width = 20, Height = 20, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Content = Icon(G.Check, 11, Theme.White), BorderThickness = new Thickness(1),
            Background = Theme.Clear, BorderBrush = Theme.Tertiary,
        };
        foreach (var k in new[] { "ToggleButtonBackgroundChecked", "ToggleButtonBackgroundCheckedPointerOver", "ToggleButtonBackgroundCheckedPressed" }) t.Resources[k] = Theme.Accent;
        foreach (var k in new[] { "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushCheckedPointerOver", "ToggleButtonBorderBrushCheckedPressed" }) t.Resources[k] = Theme.Accent;
        foreach (var k in new[] { "ToggleButtonBackgroundPointerOver", "ToggleButtonBackgroundPressed" }) t.Resources[k] = Theme.Quaternary;
        ((FontIcon)t.Content).Opacity = on ? 1 : 0;
        t.Click += (_, _) => { bool v = t.IsChecked == true; ((FontIcon)t.Content).Opacity = v ? 1 : 0; changed(v); };
        return t.Name(name);
    }

    /// A switch with no label area, so its right edge lines up with buttons.
    public static ToggleSwitch Switch(bool on, Action<bool> changed)
    {
        var s = new ToggleSwitch { IsOn = on, OnContent = null, OffContent = null, MinWidth = 0, Width = 40, MinHeight = 0, VerticalAlignment = VerticalAlignment.Center };
        s.Toggled += (_, _) => changed(s.IsOn);
        return s;
    }

    /// A small filled search field for a page's title row.
    public static Border SearchBox(TextBox field, double width)
    {
        field.Padding = new Thickness(2, 5, 4, 5);
        return new Border
        {
            Width = width, Height = 32, CornerRadius = new CornerRadius(8), Background = Theme.Field, Padding = new Thickness(10, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = Grid_("auto,*", colGap: 6, kids: [Icon(G.Search, 13, Theme.Secondary), field.At(1)]),
        };
    }

    public static ProgressRing Spinner(double size = 16, bool on = true) => new() { IsActive = on, Width = size, Height = size, MinWidth = size, MinHeight = size };
    public static UIElement BigSpinner() => new Grid { Children = { Spinner(28).With(r => { r.HorizontalAlignment = HorizontalAlignment.Center; r.VerticalAlignment = VerticalAlignment.Center; }) } };
    public static T With<T>(this T e, Action<T> f) { f(e); return e; }

    public static TextBlock Heading(string title, bool first) => Text(title, 13, Theme.Secondary, bold: true).Pad(0, first ? 0 : 8, 0, 2);

    public static StackPanel TopMessage(string title, string glyph, string text = "", bool spotify = false)
    {
        UIElement mark = spotify ? SpotifyMark() : Icon(glyph, 30, Theme.Tertiary);
        var box = new Grid { Height = 40 };
        if (mark is FrameworkElement f) { f.HorizontalAlignment = HorizontalAlignment.Center; f.VerticalAlignment = VerticalAlignment.Center; }
        box.Children.Add(mark);
        var s = Col(8, box, Text(title, 15, Theme.Secondary, bold: true).With(t => t.HorizontalAlignment = HorizontalAlignment.Center));
        if (text.Length > 0) s.Children.Add(Wrap(text, 12, Theme.Secondary).With(t => { t.TextAlignment = TextAlignment.Center; t.MaxWidth = 360; t.HorizontalAlignment = HorizontalAlignment.Center; }));
        s.Margin = new Thickness(16, 56, 16, 0);
        s.VerticalAlignment = VerticalAlignment.Top;
        return s;
    }

    /// A flat disc with the three waves cut out, same numbers as the Mac.
    static FrameworkElement SpotifyMark(double size = 32)
    {
        double K(double v) => v / 24 * size;
        double[][] w = [[5.4, 8.3, 12.6, 6.1, 18.8, 9.7], [6.0, 12.1, 12.0, 10.2, 17.5, 13.3], [6.6, 15.6, 11.6, 14.1, 16.2, 16.6]];
        double[] thick = [0.088, 0.074, 0.060];
        var g = new Grid { Width = size, Height = size };
        // WinUI can't erase, so the disc is one filled path with wave-shaped holes.
        var geo = new PathGeometry { FillRule = FillRule.EvenOdd };
        var disc = new PathFigure { StartPoint = new(0, size / 2), IsClosed = true };
        foreach (var x in new[] { size, 0 }) disc.Segments.Add(new ArcSegment { Point = new(x, size / 2), Size = new(size / 2, size / 2), SweepDirection = SweepDirection.Clockwise });
        geo.Figures.Add(disc);
        for (int i = 0; i < 3; i++)
        {
            double h = size * thick[i] / 2;
            (double X, double Y) a = (K(w[i][0]), K(w[i][1])), c = (K(w[i][2]), K(w[i][3])), b = (K(w[i][4]), K(w[i][5]));
            (double X, double Y) N((double X, double Y) p, (double X, double Y) q) { double dx = q.X - p.X, dy = q.Y - p.Y, l = Math.Sqrt(dx * dx + dy * dy); return (-dy / l * h, dx / l * h); }
            var n1 = N(a, c); var n2 = N(c, b); (double X, double Y) nm = ((n1.X + n2.X) / 2, (n1.Y + n2.Y) / 2);
            var f = new PathFigure { StartPoint = new(a.X - n1.X, a.Y - n1.Y), IsClosed = true };
            f.Segments.Add(new QuadraticBezierSegment { Point1 = new(c.X - nm.X, c.Y - nm.Y), Point2 = new(b.X - n2.X, b.Y - n2.Y) });
            f.Segments.Add(new ArcSegment { Point = new(b.X + n2.X, b.Y + n2.Y), Size = new(h, h), SweepDirection = SweepDirection.Clockwise });
            f.Segments.Add(new QuadraticBezierSegment { Point1 = new(c.X + nm.X, c.Y + nm.Y), Point2 = new(a.X + n1.X, a.Y + n1.Y) });
            f.Segments.Add(new ArcSegment { Point = new(a.X - n1.X, a.Y - n1.Y), Size = new(h, h), SweepDirection = SweepDirection.Clockwise });
            geo.Figures.Add(f);
        }
        g.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geo, Fill = Theme.Tertiary });
        return g;
    }

    static readonly Dictionary<(string, int), BitmapImage> images = [];
    static BitmapImage? Image(string? url, double size)
    {
        if (url == null || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var key = (url, (int)size);
        if (images.TryGetValue(key, out var b)) return b;
        if (images.Count > 400) images.Clear();
        return images[key] = new BitmapImage { DecodePixelWidth = (int)size, DecodePixelType = DecodePixelType.Logical, UriSource = u };
    }

    public static Border Art(string? url, double size, bool round = false)
    {
        var g = new Grid();
        g.Children.Add(Icon(G.Note, size * 0.36, Theme.Secondary));
        if (Image(url, size) is { } src) g.Children.Add(new Image { Source = src, Stretch = Stretch.UniformToFill });
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(round ? size / 2 : 6), Background = Theme.Quaternary, Child = g, VerticalAlignment = VerticalAlignment.Center };
    }

    /// A text box with no frame of its own, for use inside a panel.
    public static TextBox Bare(string placeholder, double size)
    {
        var t = new TextBox { PlaceholderText = placeholder, FontSize = size, BorderThickness = new Thickness(0), Background = Theme.Clear, MinHeight = 0, Padding = new Thickness(2, 5, 4, 5), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        foreach (var k in new[] { "TextControlBackground", "TextControlBackgroundPointerOver", "TextControlBackgroundFocused", "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlBorderBrushFocused" }) t.Resources[k] = Theme.Clear;
        t.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        t.Resources["TextControlBorderThemeThickness"] = new Thickness(0);
        return t;
    }

    /// Pill-shaped choices. Returns a row that calls pick with the chosen value.
    public static StackPanel FilterBar<T>(IEnumerable<(T Value, string Title)> options, T selected, Action<T> pick)
    {
        var s = Row(6);
        foreach (var (v, title) in options)
        {
            bool on = EqualityComparer<T>.Default.Equals(v, selected);
            var b = new Button
            {
                Content = Text(title, 12, on ? Theme.White : null, medium: true, digits: true), Padding = new Thickness(14, 5, 14, 6), MinWidth = 0, MinHeight = 0, CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(0), Background = on ? Theme.Accent : Theme.Quaternary,
            };
            if (on) b.Resources["ButtonBackgroundPointerOver"] = b.Resources["ButtonBackgroundPressed"] = Theme.Accent;
            b.Click += (_, _) => pick(v);
            AutomationProperties.SetItemStatus(b, on ? "selected" : "");
            s.Children.Add(b);
        }
        return s;
    }

    /// The segmented control in Search's title row.
    public static Border Segments<T>(IEnumerable<(T Value, string Title)> options, T selected, Action<T> pick)
    {
        var s = Row(2);
        foreach (var (v, title) in options)
        {
            bool on = EqualityComparer<T>.Default.Equals(v, selected);
            var b = new Button { Content = Text(title, 12, on ? Theme.White : null, medium: on), Padding = new Thickness(12, 3, 12, 4), MinHeight = 0, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0), Background = on ? Theme.Accent : Theme.Clear };
            if (on) b.Resources["ButtonBackgroundPointerOver"] = b.Resources["ButtonBackgroundPressed"] = Theme.Accent;
            b.Click += (_, _) => pick(v);
            s.Children.Add(b);
        }
        return new Border { Child = s, Padding = new Thickness(2), CornerRadius = new CornerRadius(8), Background = Theme.Quaternary, VerticalAlignment = VerticalAlignment.Center };
    }

    public static Grid Bar(double value, double max, bool orange = false, double? width = null)
    {
        var p = new ProgressBar { Maximum = Math.Max(max, 1), Value = value, Foreground = orange ? Theme.Orange : Theme.Accent };
        var g = new Grid { Children = { p } };
        if (width is { } w) { g.Width = w; g.HorizontalAlignment = HorizontalAlignment.Left; }
        return g;
    }
}

/// One line in a RowList. Refresh updates a view already on screen; without it
/// the view is rebuilt when Sig changes.
sealed record Row(string Key, string Sig, Func<FrameworkElement> Build)
{
    public Action<FrameworkElement>? Refresh { get; init; }
    public Action? Click { get; init; }
    public Func<MenuFlyout>? Menu { get; init; }
    public bool Heading { get; init; }
    public Thickness Padding { get; init; } = new(16, 2, 16, 2);
}

/// A virtualized list that keeps its scroll position and selection while rows change.
sealed class RowList : Grid
{
    sealed class Box(Row row) { public Row Row = row; }

    static readonly DataTemplate template = (DataTemplate)XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Border/></DataTemplate>");
    internal static Style ItemStyle()
    {
        var st = new Style(typeof(ListViewItem)) { BasedOn = (Style)Application.Current.Resources["DefaultListViewItemStyle"] };
        st.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0d));
        st.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        st.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0)));
        st.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        // Square, edge to edge: highlights meet the row dividers exactly.
        st.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(0)));
        return st;
    }

    /// No accent stripe on selected rows, and the hover highlight is drawn by
    /// the row itself so it fills the space between dividers.
    internal static void Plain(ListViewBase l, bool ownHover)
    {
        l.Resources["ListViewItemSelectionIndicatorVisualEnabled"] = false;
        if (!ownHover) return;
        foreach (var k in new[] { "ListViewItemBackgroundPointerOver", "ListViewItemBackgroundPressed" }) l.Resources[k] = Theme.Clear;
    }

    readonly ListView list = new() { IsItemClickEnabled = true, ItemTemplate = template, ItemContainerTransitions = new TransitionCollection() };
    readonly ObservableCollection<Box> boxes = [];
    bool updating;
    string? picked;

    public event Action<string?>? Selected;

    public RowList(bool select = false)
    {
        list.ItemContainerStyle = ItemStyle();
        Plain(list, true);
        list.SelectionMode = select ? ListViewSelectionMode.Single : ListViewSelectionMode.None;
        list.ItemsSource = boxes;
        list.ContainerContentChanging += (_, e) => { if (e.InRecycleQueue) Clear(e.ItemContainer); else if (e.Item is Box b) Fill(e.ItemContainer, b); };
        list.ItemClick += (_, e) => (e.ClickedItem as Box)?.Row.Click?.Invoke();
        list.SelectionChanged += (_, _) =>
        {
            if (updating) return;
            // A group heading toggles; it never becomes the selection.
            if (list.SelectedItem is Box { Row.Heading: true }) { Select(picked); return; }
            picked = (list.SelectedItem as Box)?.Row.Key;
            Selected?.Invoke(picked);
        };
        list.ContextRequested += OnMenu;
        Children.Add(list);
    }

    void OnMenu(UIElement s, ContextRequestedEventArgs e)
    {
        var d = e.OriginalSource as DependencyObject;
        while (d != null && d is not ListViewItem) d = VisualTreeHelper.GetParent(d);
        if (d is not ListViewItem item || list.ItemFromContainer(item) is not Box { Row.Menu: { } menu }) return;
        e.Handled = true;
        if (e.TryGetPosition(item, out var p)) menu().ShowAt(item, p); else menu().ShowAt(item);
    }

    static void Clear(SelectorItem c) { if (c.ContentTemplateRoot is Border b) b.Child = null; }

    static void Fill(SelectorItem c, Box box)
    {
        if (c.ContentTemplateRoot is not Border b) return;
        var v = box.Row.Build();
        b.Child = v;
        b.Background = Theme.Clear;
        if (b.Tag == null)
        {
            b.Tag = true;
            void Off() => b.Background = Theme.Clear;
            b.PointerEntered += (_, _) => b.Background = Theme.AltHover;
            b.PointerExited += (_, _) => Off();
            b.PointerCanceled += (_, _) => Off();
            b.PointerCaptureLost += (_, _) => Off();
        }
        b.Padding = box.Row.Padding;
        b.BorderBrush = Theme.Divider;
        b.BorderThickness = new Thickness(0, 0, 0, box.Row.Heading ? 0 : 1);
        // Headings you can click (to fold a group) take the pointer; the rest don't.
        c.IsHitTestVisible = !box.Row.Heading || box.Row.Click != null;
        c.IsTabStop = !box.Row.Heading;
    }

    public void Update(List<Row> rows)
    {
        updating = true;
        try
        {
            if (!rows.Select(r => r.Key).SequenceEqual(boxes.Select(b => b.Row.Key)))
            {
                var keys = rows.Select(r => r.Key).ToHashSet();
                for (int i = boxes.Count - 1; i >= 0; i--) if (!keys.Contains(boxes[i].Row.Key)) boxes.RemoveAt(i);
                for (int i = 0; i < rows.Count; i++)
                {
                    if (i < boxes.Count && boxes[i].Row.Key == rows[i].Key) continue;
                    int at = -1;
                    for (int j = i + 1; j < boxes.Count; j++) if (boxes[j].Row.Key == rows[i].Key) { at = j; break; }
                    if (at >= 0) { var b = boxes[at]; boxes.RemoveAt(at); boxes.Insert(i, b); }
                    else boxes.Insert(i, new Box(rows[i]));
                }
            }
            for (int i = 0; i < rows.Count; i++)
            {
                var old = boxes[i].Row;
                boxes[i].Row = rows[i];
                if (old.Sig == rows[i].Sig || list.ContainerFromIndex(i) is not ListViewItem c) continue;
                if (rows[i].Refresh is { } f && (c.ContentTemplateRoot as Border)?.Child is FrameworkElement v) f(v); else Fill(c, boxes[i]);
            }
        }
        finally { updating = false; }
    }

    public void Select(string? key) { updating = true; picked = key; list.SelectedItem = boxes.FirstOrDefault(b => b.Row.Key == key); updating = false; }
}

/// The details panel on the right. Drag its left edge to resize it; the width is
/// remembered and shared by Queue and Needs attention.
sealed class SidePanel : Grid
{
    sealed class Grip : Grid { public Grip() => ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast); }

    const double Min = 300, Max = 900;
    static double Saved => double.TryParse(AppSettings.Get("inspectorWidth"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var w) ? Math.Clamp(w, Min, Max) : 360;

    public SidePanel(UIElement child)
    {
        Width = Saved;
        Children.Add(new Border { BorderBrush = Theme.Divider, BorderThickness = new Thickness(1, 0, 0, 0), Child = child });
        var grip = new Grip { Width = 6, HorizontalAlignment = HorizontalAlignment.Left, Background = Theme.Clear };
        Children.Add(grip);
        bool dragging = false;
        double startX = 0, startW = 0;
        grip.PointerEntered += (_, _) => grip.Background = Theme.Divider;
        grip.PointerExited += (_, _) => { if (!dragging) grip.Background = Theme.Clear; };
        grip.PointerPressed += (_, e) =>
        {
            dragging = grip.CapturePointer(e.Pointer);
            startX = e.GetCurrentPoint(null).Position.X;
            startW = ActualWidth;
            e.Handled = true;
        };
        grip.PointerMoved += (_, e) =>
        {
            if (!dragging) return;
            // The list keeps at least 360 px.
            double room = Parent is FrameworkElement p ? p.ActualWidth - 360 : Max;
            Width = Math.Clamp(startW - (e.GetCurrentPoint(null).Position.X - startX), Min, Math.Max(Min, Math.Min(Max, room)));
        };
        void End()
        {
            if (!dragging) return;
            dragging = false;
            grip.Background = Theme.Clear;
            AppSettings.Set("inspectorWidth", Width.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        grip.PointerReleased += (_, e) => { grip.ReleasePointerCapture(e.Pointer); End(); };
        grip.PointerCaptureLost += (_, _) => End();
        // Another screen may have resized it meanwhile.
        Loaded += (_, _) => Width = Saved;
    }
}

/// Explorer, the clipboard, the browser.
static class Shell
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr ILCreateFromPathW(string path);
    [DllImport("shell32.dll")] static extern int SHOpenFolderAndSelectItems(IntPtr folder, uint count, IntPtr[]? items, uint flags);
    [DllImport("shell32.dll")] static extern void ILFree(IntPtr p);
    [DllImport("user32.dll")] static extern bool MessageBeep(uint type);

    public static void Beep() => MessageBeep(0);

    public static void Reveal(params string[] paths)
    {
        var there = paths.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();
        if (there.Length == 0) { Beep(); return; }
        foreach (var g in there.GroupBy(p => Path.GetDirectoryName(p) ?? p, Paths.Comparer))
        {
            var folder = ILCreateFromPathW(g.Key);
            var items = g.Select(ILCreateFromPathW).Where(i => i != IntPtr.Zero).ToArray();
            try { if (folder != IntPtr.Zero && items.Length > 0) SHOpenFolderAndSelectItems(folder, (uint)items.Length, items, 0); }
            catch { }
            finally { foreach (var i in items) ILFree(i); if (folder != IntPtr.Zero) ILFree(folder); }
        }
    }

    public static void Open(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); } catch { Beep(); }
    }
    /// Web links only: a result from a search must never start a program.
    public static void OpenUrl(string url) { if (Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") Open(u!.AbsoluteUri); }
    public static void OpenLibrary() { try { Directory.CreateDirectory(AppSettings.LibraryFolder); } catch { } Open(AppSettings.LibraryFolder); }
    public static void OpenRecycleBin() => Open("shell:RecycleBinFolder");

    public static void Copy(string s) { try { var d = new DataPackage(); d.SetText(s); Clipboard.SetContent(d); } catch { } }
    public static async Task<string> Pasted()
    {
        try { var c = Clipboard.GetContent(); return c.Contains(StandardDataFormats.Text) ? await c.GetTextAsync() : ""; } catch { return ""; }
    }
}

static class Ask
{
    static bool open;

    /// Only one dialog can be up at a time.
    public static async Task<bool> Show(ContentDialog d)
    {
        if (open) return false;
        open = true;
        try { d.XamlRoot = App.Window.Content.XamlRoot; d.RequestedTheme = ((FrameworkElement)App.Window.Content).ActualTheme; return await d.ShowAsync() == ContentDialogResult.Primary; }
        catch { return false; }
        finally { open = false; }
    }

    public static Task<bool> Confirm(string title, string text, string yes) => Show(new ContentDialog
    {
        Title = title, Content = W.Wrap(text), PrimaryButtonText = yes, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
    });
}

/// A page with a title row. Refresh runs whenever something changed.
abstract class Screen : Grid
{
    public abstract string Title { get; }
    public virtual UIElement? Center => null;
    public virtual UIElement? Actions => null;
    /// Set when there's a page to go back to.
    public virtual Action? Back => null;
    public event Action? HeaderChanged;
    protected void RaiseHeader() => HeaderChanged?.Invoke();
    protected static QueueController C => App.Window.Controller;
    public virtual void Shown() { }
    public virtual void FocusSearch() { }
    public abstract void Refresh();
}
