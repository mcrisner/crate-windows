using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media.Animation;

namespace CrateUI;

/// A plain table: sorting reloads the rows at once, with nothing animated.
sealed class HistoryScreen : Screen
{
    static readonly (HistoryColumn Column, string Title, double Min, double Width)[] columns =
        [(HistoryColumn.title, "Title", 110, 240), (HistoryColumn.artist, "Artist", 90, 200), (HistoryColumn.source, "Source", 60, 95), (HistoryColumn.quality, "Quality", 60, 95), (HistoryColumn.result, "Result", 70, 120), (HistoryColumn.date, "Date", 110, 150)];
    static readonly DataTemplate template = (DataTemplate)XamlReader.Load("<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'><Grid Height='28'/></DataTemplate>");

    readonly TextBox search = W.Bare("Search history", 13);
    readonly Border searchBox;
    readonly Button clearAll;
    readonly ListView list = new() { SelectionMode = ListViewSelectionMode.Extended, ItemTemplate = template, ItemContainerTransitions = new TransitionCollection() };
    readonly Grid header = new() { Height = 30 }, table = W.Grid_(rows: "auto,*");
    readonly TextBlock[] arrows = new TextBlock[6];
    readonly double[] widths = columns.Select(c => c.Width).ToArray();
    readonly StackPanel empty = W.TopMessage("No history yet", G.Clock, "Finished and skipped tracks are listed here."), none = W.TopMessage("No matches", G.Search);
    HistorySort sort = HistorySort.Load();
    List<HistoryEntry> shown = [];
    List<HistoryEntry>? input;
    string query = "";

    public HistoryScreen()
    {
        for (int i = 0; i < 6; i++)
        {
            int n = i;
            header.ColumnDefinitions.Add(new() { Width = new GridLength(widths[i]) });
            arrows[i] = W.Text("", 10, Theme.Secondary);
            var b = new Button
            {
                Content = W.Row(6, W.Text(columns[i].Title, 12, Theme.Secondary, medium: true), arrows[i]), Background = Theme.Clear, BorderThickness = new Thickness(0), Padding = new Thickness(4, 0, 8, 0), MinHeight = 0, CornerRadius = new CornerRadius(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
            };
            b.Click += (_, _) => SortBy(columns[n].Column);
            header.Children.Add(b.At(i));
            header.Children.Add(Grip(n).At(i));
        }
        var headBox = new Border { Child = header, Padding = new Thickness(16, 0, 16, 0), BorderBrush = Theme.Divider, BorderThickness = new Thickness(0, 0, 0, 1) };
        list.ItemContainerStyle = RowList.ItemStyle();
        RowList.Plain(list, false);
        searchBox = W.SearchBox(search, 200);
        clearAll = W.Button("Clear History…", AskClear, help: "Empty this list. Files and playlists aren't affected.");
        list.ContainerContentChanging += Fill;
        list.DoubleTapped += (_, e) => { if (Clicked(e.OriginalSource) is { } h) Reveal(Target(h)); };
        list.ContextRequested += OnMenu;
        list.SizeChanged += (_, e) => Fit(e.NewSize.Width - 32);
        table.Children.Add(headBox);
        table.Children.Add(list.At(0, 1));
        table.Children.Add(none.At(0, 1));
        RowDefinitions.Add(new());
        RowDefinitions.Add(new() { Height = GridLength.Auto });
        Children.Add(table);
        Children.Add(empty);
        var foot = W.Grid_("*,auto", kids: [clearAll.At(1)]);
        foot.Margin = new Thickness(16, 8, 16, 12);
        Children.Add(foot.At(0, 1));
        search.TextChanged += (_, _) => { query = search.Text; input = null; Refresh(); };
    }

    public override string Title => "History";
    public override UIElement? Actions => searchBox;

    async void AskClear()
    {
        if (await Ask.Confirm("Clear history?", "This empties the History list and can't be undone. Your files and playlists aren't affected.", $"Clear {C.History.Count} Entries")) C.ClearHistory();
    }
    public override void FocusSearch() => search.Focus(FocusState.Programmatic);

    /// Drag to resize a column.
    FrameworkElement Grip(int n)
    {
        var g = new Border { Width = 8, Background = Theme.Clear, HorizontalAlignment = HorizontalAlignment.Right, ManipulationMode = ManipulationModes.TranslateX, Child = new Border { Width = 1, Background = Theme.Divider, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 6) } };
        g.ManipulationDelta += (_, e) => { widths[n] = Math.Max(columns[n].Min, widths[n] + e.Delta.Translation.X); Apply(); };
        return g;
    }

    /// Columns share the width evenly, never below their minimum.
    void Fit(double room)
    {
        double total = widths.Sum();
        if (room <= 0 || Math.Abs(room - total) < 1) return;
        double k = room / total;
        for (int i = 0; i < 6; i++) widths[i] = Math.Max(columns[i].Min, widths[i] * k);
        Apply();
    }

    void Apply()
    {
        Set(header);
        if (list.ItemsPanelRoot == null) return;
        foreach (var c in list.ItemsPanelRoot.Children) if (c is ListViewItem { ContentTemplateRoot: Grid g }) Set(g);
        void Set(Grid g) { for (int i = 0; i < Math.Min(6, g.ColumnDefinitions.Count); i++) g.ColumnDefinitions[i].Width = new GridLength(widths[i]); }
    }

    void Fill(ListViewBase s, ContainerContentChangingEventArgs e)
    {
        if (e.InRecycleQueue || e.Item is not HistoryEntry h || e.ItemContainer.ContentTemplateRoot is not Grid g) return;
        if (g.Children.Count == 0)
        {
            g.Padding = new Thickness(16, 0, 16, 0);
            g.VerticalAlignment = VerticalAlignment.Stretch;
            for (int i = 0; i < 6; i++)
            {
                g.ColumnDefinitions.Add(new() { Width = new GridLength(widths[i]) });
                g.Children.Add(W.Text("", 13, digits: i is 3 or 5).Pad(4, 0, 8, 0).At(i));
            }
        }
        else for (int i = 0; i < 6; i++) g.ColumnDefinitions[i].Width = new GridLength(widths[i]);
        string[] t = [h.Title, h.Artist, h.SourceName, h.Quality ?? "–", h.ResultName, Short(h.Date)];
        for (int i = 0; i < 6; i++) ((TextBlock)g.Children[i]).Text = t[i];
        ToolTipService.SetToolTip(g, Text.Dots(h.Title, h.Artist));
        g.Background = e.ItemIndex % 2 == 1 ? Theme.AltRow : Theme.Clear;
        e.Handled = true;
    }

    void SortBy(HistoryColumn c)
    {
        sort = sort.Column == c ? sort with { Ascending = !sort.Ascending } : new(c, c != HistoryColumn.date);
        sort.Save();
        Show_();
        if (shown.Count > 0) list.ScrollIntoView(shown[0]);
    }

    public override void Refresh()
    {
        if (ReferenceEquals(input, C.History)) return;
        input = C.History;
        Show_();
    }

    void Show_()
    {
        var all = C.History;
        var rows = query.Length == 0 ? all : all.Where(h => h.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) || h.Artist.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        var picked = list.SelectedItems.OfType<HistoryEntry>().Select(h => h.Id).ToHashSet();
        shown = sort.Sorted(rows);
        list.ItemsSource = shown;
        if (picked.Count > 0)
            for (int i = 0; i < shown.Count; i++) if (picked.Contains(shown[i].Id)) list.SelectRange(new ItemIndexRange(i, 1));
        for (int i = 0; i < 6; i++) arrows[i].Text = columns[i].Column == sort.Column ? (sort.Ascending ? "▲" : "▼") : "";
        empty.Show(all.Count == 0);
        table.Show(all.Count > 0);
        clearAll.IsEnabled = all.Count > 0;
        none.Show(rows.Count == 0);
    }

    HistoryEntry? Clicked(object source)
    {
        var d = source as DependencyObject;
        while (d != null && d is not ListViewItem) d = VisualTreeHelper.GetParent(d);
        return d is ListViewItem i ? list.ItemFromContainer(i) as HistoryEntry : null;
    }

    /// The selection, or just the row that was clicked outside it.
    List<HistoryEntry> Target(HistoryEntry h)
    {
        var s = list.SelectedItems.OfType<HistoryEntry>().ToList();
        return s.Contains(h) ? s : [h];
    }

    static void Reveal(List<HistoryEntry> e) => Shell.Reveal(e.Select(h => h.Path).OfType<string>().ToArray());

    void OnMenu(UIElement s, ContextRequestedEventArgs e)
    {
        if (Clicked(e.OriginalSource) is not { } h) return;
        e.Handled = true;
        var t = Target(h);
        var m = W.Menu(W.Item("Reveal in Explorer", () => Reveal(t), t.Any(x => x.Path != null)), W.Item(t.Count == 1 ? "Copy Source Link" : "Copy Source Links", () => Shell.Copy(string.Join("\r\n", t.Select(x => x.SourceURL)))));
        if (e.TryGetPosition(list, out var p)) m.ShowAt(list, p); else m.ShowAt(list);
    }

    /// "Nov 30, 7:11 PM"; the year is added for earlier years.
    internal static string Short(DateTime utc)
    {
        var d = utc.ToLocalTime();
        return $"{d.ToString(d.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy")}, {Text.Time(d)}";
    }
}
